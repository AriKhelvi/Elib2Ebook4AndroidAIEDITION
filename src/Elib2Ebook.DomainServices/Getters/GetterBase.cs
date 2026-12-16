using System.Collections.Concurrent;
using System.Net;
using System.Text;
using System.Web;
using Elib2Ebook.Domain.Book;
using Elib2Ebook.Domain.Common;
using Elib2Ebook.DomainServices.Configs;
using Elib2Ebook.DomainServices.Extensions;
using Elib2Ebook.DomainServices.Misc;
using EpubSharp;
using HtmlAgilityPack;
using HtmlAgilityPack.CssSelectors.NetCore;
using Microsoft.Extensions.Logging;

namespace Elib2Ebook.DomainServices.Getters;

public abstract class GetterBase(BookGetterConfig config) : IDisposable
{
    protected readonly BookGetterConfig Config = config;

    protected abstract Uri SystemUrl { get; }

    protected virtual string GetId(Uri url)
        => url.Segments.Last().Trim('/');

    public virtual bool IsSameUrl(Uri url)
    {
        return SystemUrl.IsSameHost(url);
    }

    protected virtual HttpRequestMessage GetImageRequestMessage(Uri uri)
    {
        var message = new HttpRequestMessage(HttpMethod.Get, uri);
        message.Version = Config.Client.DefaultRequestVersion;

        foreach (var header in Config.Client.DefaultRequestHeaders)
        {
            message.Headers.TryAddWithoutValidation(header.Key, header.Value);
        }

        return message;
    }

    private enum ImageKind { Cover, Illustration, RequiredPage }

    /// <summary>Обложка книги. Для изображений в главах и вложениях используется SaveIllustration.</summary>
    protected Task<TempFile> SaveImage(Uri uri) => SaveImageCore(uri, ImageKind.Cover);

    /// <summary>Необязательная иллюстрация или вложение. В книге их может быть много.</summary>
    protected Task<TempFile> SaveIllustration(Uri uri) => SaveImageCore(uri, ImageKind.Illustration);

    /// <summary>Обязательная страница комикса: ошибка не должна превращаться в пропуск изображения.</summary>
    protected Task<TempFile> SaveRequiredImage(Uri uri) => SaveImageCore(uri, ImageKind.RequiredPage);

    /// <summary>Предел сетевого ожидания необязательной картинки, без паузы очереди.</summary>
    protected virtual TimeSpan OptionalImageTimeout => TimeSpan.FromSeconds(60);

    private async Task<TempFile> SaveImageCore(Uri uri, ImageKind kind)
    {
        var required = kind == ImageKind.RequiredPage;
        var label = uri.Scheme == "data" ? "встроенное изображение" : LogText.Clean(uri.ToString());
        try
        {
            Config.CancellationToken.ThrowIfCancellationRequested();
            Config.Logger.LogInformation($"Загружаю картинку {label}");
            if (uri.Scheme == "data")
            {
                var data = uri.OriginalString;
                var comma = data.IndexOf(',');
                if (comma < 0 || comma > 128) throw new FormatException("Некорректный заголовок встроенного изображения");
                var header = data[5..comma];
                var mime = header.Split(';')[0].ToLowerInvariant();
                var embeddedExtension = mime switch
                {
                    "image/jpeg" => ".jpg", "image/png" => ".png", "image/gif" => ".gif",
                    "image/webp" => ".webp", "image/svg+xml" => ".svg", "image/bmp" => ".bmp",
                    _ => throw new FormatException("Неподдерживаемый тип встроенного изображения")
                };
                if (!header.EndsWith(";base64", StringComparison.OrdinalIgnoreCase))
                    throw new FormatException("Встроенное изображение должно быть в формате base64");
                // Предохраняет от чрезмерного выделения памяти при повреждённой странице.
                if (data.Length - comma > 32 * 1024 * 1024) throw new FormatException("Встроенное изображение слишком большое (более 24 МБ)");
                var bytes = Convert.FromBase64String(data[(comma + 1)..]);
                if (bytes.Length == 0) throw new FormatException("Пустое встроенное изображение");
                var embedded = await TempFile.Create(uri, Config.TempFolder.Path, Guid.NewGuid() + embeddedExtension, bytes);
                Config.Logger.LogInformation($"Загружена картинка: {label} ({bytes.Length} байт)");
                return embedded;
            }
            if (uri.Scheme is not ("http" or "https")) throw new FormatException("Неподдерживаемая схема адреса изображения");
            // Обложка одна на книгу. Для остальных картинок сохраняем прежний предел.
            // Более короткие таймауты заголовков и простоя применяет RequestPolicyHandler.
            var imageTimeout = OptionalImageTimeout;
            if (kind == ImageKind.Illustration && imageTimeout > TimeSpan.FromSeconds(30))
                imageTimeout = TimeSpan.FromSeconds(30);
            if (Config.Client.Timeout != Timeout.InfiniteTimeSpan && Config.Client.Timeout < imageTimeout)
                imageTimeout = Config.Client.Timeout;
            var imageBudget = required ? null : new RequestPolicyHandler.ImageRequestBudget(imageTimeout);
            var imageClient = required ? Config.Client : Config.OptionalImageClient;
            using var response = await imageClient.SendWithTriesAsync(() =>
            {
                var request = GetImageRequestMessage(uri);
                // Переопределения GetImageRequestMessage могли полагаться на default headers
                // основного клиента. Копируем актуальные значения, не заменяя заголовки запроса.
                foreach (var header in Config.Client.DefaultRequestHeaders)
                    if (!request.Headers.Contains(header.Key))
                        request.Headers.TryAddWithoutValidation(header.Key, header.Value);
                if (request.RequestUri is { IsAbsoluteUri: false } && Config.Client.BaseAddress != null)
                    request.RequestUri = new Uri(Config.Client.BaseAddress, request.RequestUri);
                RequestPolicyHandler.ScopeImageCredentials(request, SystemUrl, uri);
                if (imageBudget != null) RequestPolicyHandler.SetOptionalImageTimeout(request, imageBudget);
                return request;
            }, cancellationToken: Config.CancellationToken,
                completionOption: required ? HttpCompletionOption.ResponseContentRead : HttpCompletionOption.ResponseHeadersRead);
            response.EnsureDownloadSuccess();
            if (response.Content.Headers.ContentType?.MediaType is "text/html" or "application/json")
                throw new FormatException("Сайт вернул страницу ошибки вместо изображения");

            await using var stream = await response.Content.ReadAsStreamAsync();

            var extension = response.Content.Headers.ContentType?.MediaType?.ToLowerInvariant() switch
            {
                "image/jpeg" => ".jpg", "image/png" => ".png", "image/gif" => ".gif",
                "image/webp" => ".webp", "image/svg+xml" => ".svg", "image/bmp" => ".bmp",
                _ => Path.GetExtension(uri.GetFileName())
            };
            var fullName = Guid.NewGuid() + (string.IsNullOrWhiteSpace(extension) ? ".jpg" : extension);

            var image = await TempFile.Create(uri, Config.TempFolder.Path, fullName, stream);
            if (image == null) throw new FormatException("Сайт вернул пустое изображение");
            Config.Logger.LogInformation($"Загружена картинка {label}");
            return image;
        }
        catch (OperationCanceledException ex) when (!required && !Config.CancellationToken.IsCancellationRequested && ex.InnerException is TimeoutException)
        {
            if (kind == ImageKind.Cover)
                Config.Logger.LogWarning("Не удалось загрузить обложку {Image}: истекло время ожидания. Книга будет сохранена без обложки.", label);
            else
                Config.Logger.LogWarning("Не удалось загрузить изображение {Image}: истекло время ожидания. Книга будет сохранена без этой картинки.", label);
            return null;
        }
        catch (OperationCanceledException) { throw; }
        // После ограничения частоты нельзя продолжать закачку остальных картинок как после обычного 404.
        catch (HttpRequestException ex) when (ex.StatusCode == HttpStatusCode.TooManyRequests) { throw; }
        catch (SiteRequestLimitException) { throw; }
        catch (Exception ex)
        {
            Config.CancellationToken.ThrowIfCancellationRequested();
            Config.Logger.LogWarning($"Не удалось загрузить изображение {label}: {LogText.Clean(ex.Message)}");
            if (required) throw;
            return null;
        }
    }

    /// <summary>
    /// Загрузка изображений отдельной части
    /// </summary>
    /// <param name="doc"></param>
    /// <param name="baseUri"></param>
    protected virtual async Task<IEnumerable<TempFile>> GetImages(HtmlDocument doc, Uri baseUri)
    {
        // В CBZ картинки составляют саму книгу. Общий HTML-загрузчик используется
        // и MangaLib, и текстовыми сайтами: страницы архива пропускать нельзя.
        var required = Config.Options.Format?.Contains("cbz", StringComparer.OrdinalIgnoreCase) == true;
        var images = new ConcurrentBag<Tuple<TempFile, int>>();
        var toRemove = new ConcurrentBag<HtmlNode>();
        var tuples = doc.QuerySelectorAll("img, image").Select((img, i) => Tuple.Create(img, i));
        await Parallel.ForEachAsync(
            tuples,
            async (t, _) =>
            {
                var img = t.Item1;

                if (Config.Options.NoImage)
                {
                    toRemove.Add(img);
                    return;
                }

                var path = img.Attributes["src"]?.Value;
                if (string.IsNullOrWhiteSpace(path)) path = img.Attributes["data-src"]?.Value;
                if (string.IsNullOrWhiteSpace(path))
                {
                    if (required)
                        throw new InvalidOperationException($"Не получен адрес страницы комикса {t.Item2 + 1}. Неполный комикс не будет сохранён.");
                    toRemove.Add(img);
                    return;
                }

                if (!Uri.TryCreate(baseUri, path, out var uri))
                {
                    if (required)
                        throw new InvalidOperationException($"Получен некорректный адрес страницы комикса {t.Item2 + 1}. Неполный комикс не будет сохранён.");
                    Config.Logger.LogWarning("Не удалось загрузить изображение: некорректный адрес");
                    toRemove.Add(img);
                    return;
                }

                var image = required ? await SaveRequiredImage(uri) : await SaveIllustration(uri);
                if (image == null)
                {
                    toRemove.Add(img);
                    return;
                }

                img.Attributes.RemoveAll();
                img.Attributes.Add("src", image.FullName);
                images.Add(Tuple.Create(image, t.Item2));
            });

        foreach (var node in toRemove)
        {
            node.Remove();
        }

        return images.OrderBy(t => t.Item2).Select(t => t.Item1);
    }

    public virtual Task Authorize()
    {
        return Task.CompletedTask;
    }

    /// <summary>Подготавливает загрузчик к сохранённому сеансу браузера без повторного входа.</summary>
    public virtual Task AuthorizeBrowserSession()
    {
        return Task.CompletedTask;
    }

    private static int GetIndexByName<T>(ICollection<T> toc, Func<T, string> selector, string name)
    {
        var result = toc
            .Select((chapter, index) => new
            {
                chapter, index
            })
            .FirstOrDefault(c => string.Equals(selector(c.chapter)?.Trim(), name, StringComparison.InvariantCultureIgnoreCase))
            ?.index;

        if (!result.HasValue)
        {
            throw new Exception($"Глава с названием {name.CoverQuotes()} не найдена");
        }

        return result.Value + 1;
    }

    private static HtmlDocument SliceBook(EpubBook epubBook, EpubChapter epubChapter)
    {
        var doc = new HtmlDocument();

        var startChapter = epubBook.Resources.Html.First(h => HttpUtility.UrlDecode(h.AbsolutePath) == HttpUtility.UrlDecode(epubChapter.AbsolutePath));
        var startIndex = epubBook.Resources.Html.IndexOf(startChapter);

        var chapter = EpubImportLinks.Parse(epubBook.Resources.Html[startIndex].TextContent);
        foreach (var node in chapter.QuerySelector("body").ChildNodes)
        {
            doc.DocumentNode.AppendChild(node);
        }

        for (var i = startIndex + 1; i < epubBook.Resources.Html.Count; i++)
        {
            var chapterContent = epubBook.Resources.Html[i];
            if (chapterContent.AbsolutePath == epubChapter.Next?.AbsolutePath)
            {
                break;
            }

            chapter = EpubImportLinks.Parse(chapterContent.TextContent);
            foreach (var node in chapter.QuerySelector("body").ChildNodes)
            {
                doc.DocumentNode.AppendChild(node);
            }
        }

        return doc;
    }

    protected async Task<IEnumerable<Chapter>> FillChaptersFromEpub(TempFile shortFile, bool splitNumberedHeadings = false)
    {
        var result = new List<Chapter>();
        if (Config.Options.NoChapters)
        {
            return result;
        }

        await using var stream = shortFile.GetStream();
        var epubBook = EpubReader.Read(stream, true, Encoding.UTF8);
        var importedLinks = EpubImportLinks.Prepare(epubBook);

        if (epubBook.TableOfContents.Count > 0)
        {
            var current = epubBook.TableOfContents.First();
            var startedFiles = new HashSet<string>(StringComparer.Ordinal);

            do
            {
                Config.Logger.LogInformation($"Загружаю главу {current.Title.CoverQuotes()}");

                var chapter = new Chapter
                {
                    Title = current.Title
                };

                var content = GetContent(epubBook, current);
                if (startedFiles.Add(current.AbsolutePath)) EpubImportLinks.EnsureFileAnchors(content, current.AbsolutePath, importedLinks);
                chapter.Images = await GetImages(content, epubBook);
                ChapterContentCleaner.RemoveLeadingTitle(content.DocumentNode, chapter.Title);
                EpubImportLinks.RemoveClonedAnchors(content, importedLinks);
                chapter.Content = content.DocumentNode.InnerHtml;
                result.Add(chapter);
            } while ((current = current.Next) != null);
        }
        else
        {
            // Отсутствие распознанного оглавления не отменяет границы файлов в spine.
            // Сохраняем их по порядку чтения, не угадывая разделы внутри одного HTML.
            var textFiles = epubBook.SpecialResources.HtmlInReadingOrder.ToList();
            var skippedAnchors = new List<HtmlNode>();
            for (var index = 0; index < textFiles.Count; index++)
            {
                var textFile = textFiles[index];
                var textFileDoc = EpubImportLinks.Parse(textFile.TextContent);
                var body = textFileDoc.DocumentNode.QuerySelector("body");
                var sourceContent = body ?? textFileDoc.DocumentNode;
                var heading = sourceContent.Descendants().FirstOrDefault(node =>
                    node.Name is "h1" or "h2" or "h3" or "h4" or "h5" or "h6"
                    && !string.IsNullOrWhiteSpace(WebUtility.HtmlDecode(node.InnerText)));
                var title = WebUtility.HtmlDecode(heading?.InnerText
                    ?? textFileDoc.QuerySelector("head title")?.InnerText)?.Trim();
                if (string.IsNullOrWhiteSpace(title))
                    title = textFiles.Count == 1 && !string.IsNullOrWhiteSpace(epubBook.Title)
                        ? epubBook.Title : $"Раздел {index + 1}";

                var content = EpubImportLinks.Parse(sourceContent.InnerHtml);
                var images = (await GetImages(content, epubBook)).ToList();
                // Пустой служебный файл или обложка после выключения картинок не являются главой.
                // Изобразительные разделы сохраняем, если их содержимое осталось доступно.
                if (string.IsNullOrWhiteSpace(WebUtility.HtmlDecode(content.DocumentNode.InnerText))
                    && content.QuerySelector("img, svg, math, video, audio, object") == null)
                {
                    // Ссылки на пропущенную пустую страницу должны вести в ближайший раздел.
                    foreach (var node in content.DocumentNode.Descendants())
                    {
                        var attributes = node.Attributes.Where(attribute => attribute.Name == "id"
                            || node.Name == "a" && attribute.Name == "name").ToArray();
                        if (attributes.Length == 0) continue;
                        var anchor = content.CreateElement(node.Name == "a" ? "a" : "span");
                        foreach (var attribute in attributes) anchor.SetAttributeValue(attribute.Name, attribute.Value);
                        skippedAnchors.Add(anchor);
                    }
                    continue;
                }

                foreach (var anchor in skippedAnchors.AsEnumerable().Reverse()) content.DocumentNode.PrependChild(anchor);
                skippedAnchors.Clear();

                Config.Logger.LogInformation($"Загружаю главу {title.CoverQuotes()}");
                ChapterContentCleaner.RemoveLeadingTitle(content.DocumentNode, title);
                EpubImportLinks.RemoveClonedAnchors(content, importedLinks);
                result.Add(new Chapter
                {
                    Title = title, Images = images, Content = content.DocumentNode.InnerHtml
                });
            }
            if (skippedAnchors.Count > 0 && result.Count > 0)
            {
                var content = EpubImportLinks.Parse(string.Empty);
                foreach (var anchor in skippedAnchors) content.DocumentNode.AppendChild(anchor);
                EpubImportLinks.RemoveClonedAnchors(content, importedLinks);
                result[^1].Content += content.DocumentNode.InnerHtml;
            }
        }

        return splitNumberedHeadings ? EpubChapterSplitter.Split(result, epubBook.Title) : result;
    }

    private async Task<IEnumerable<TempFile>> GetImages(HtmlDocument doc, EpubBook book)
    {
        var images = new List<TempFile>();
        foreach (var img in doc.QuerySelectorAll("img"))
        {
            if (Config.Options.NoImage)
            {
                RemoveImageKeepingAnchor(img);
                continue;
            }

            var path = img.Attributes["src"]?.Value;
            if (string.IsNullOrWhiteSpace(path))
            {
                RemoveImageKeepingAnchor(img);
                continue;
            }

            var t = book.Resources.Images.FirstOrDefault(i => i.AbsolutePath.EndsWith(path.Trim('.')));
            if (t == null)
            {
                RemoveImageKeepingAnchor(img);
                continue;
            }

            if (t.Content == null || t.Content.Length == 0)
            {
                RemoveImageKeepingAnchor(img);
                continue;
            }

            var image = await TempFile.Create(null, Config.TempFolder.Path, t.Href, t.Content);
            img.Attributes["src"].Value = image.FullName;
            images.Add(image);
        }

        return images;
    }

    private static void RemoveImageKeepingAnchor(HtmlNode image)
    {
        if (image.Attributes["id"] is { } id)
        {
            var anchor = image.OwnerDocument.CreateElement("span");
            anchor.SetAttributeValue("id", id.Value);
            image.ParentNode.ReplaceChild(anchor, image);
        }
        else image.Remove();
    }

    protected IEnumerable<T> SliceToc<T>(ICollection<T> toc, Func<T, string> selector)
    {
        var start = Config.Options.Start;
        var end = Config.Options.End;

        var startName = (Config.Options.StartName ?? string.Empty).Trim();
        var endName = (Config.Options.EndName ?? string.Empty).Trim();

        if (!string.IsNullOrWhiteSpace(startName))
        {
            start = GetIndexByName(toc, selector, startName);
        }

        if (!string.IsNullOrWhiteSpace(endName))
        {
            end = GetIndexByName(toc, selector, endName);
        }

        IEnumerable<T> selected;
        var firstPosition = 1;
        if (start.HasValue && end.HasValue)
        {
            var startIndex = start.Value >= 0 ? start.Value : toc.Count + start.Value + 1;
            var endIndex = end.Value >= 0 ? end.Value : toc.Count + end.Value;

            selected = toc.Skip(startIndex - 1).Take(endIndex - startIndex + 1);
            firstPosition = Math.Max(1, startIndex);
        }
        else if (start.HasValue)
        {
            var startIndex = start.Value >= 0 ? start.Value : toc.Count + start.Value + 1;
            selected = toc.Skip(startIndex - 1);
            firstPosition = Math.Max(1, startIndex);
        }
        else if (end.HasValue)
        {
            var endIndex = end.Value >= 0 ? end.Value : toc.Count + end.Value;
            selected = toc.Take(endIndex);
        }
        else selected = toc;

        // Проверяем оглавление до первого запроса главы, чтобы не тратить трафик
        // и не превращать превышение лимита в молча обрезанную книгу.
        var chapters = selected.ToList();
        Config.ValidateSelectedChapterCount?.Invoke(chapters.Count);
        // Не пересчитываем диапазон после загрузки: отказ одной главы не должен
        // превратить выбранные 101–200 в ошибочную подпись 1–99.
        Config.Options.SelectedChapterRange = chapters.Count > 0 &&
            (start.HasValue || end.HasValue || startName.Length > 0 || endName.Length > 0)
            ? new ChapterSelection(firstPosition, firstPosition + chapters.Count - 1,
                selector(chapters[0]), selector(chapters[^1]))
            : null;
        Config.Logger?.LogDebug("Оглавление: найдено {Total}; выбрано {Selected}; позиции {First}–{Last}; названия {FirstTitle} / {LastTitle}",
            toc.Count, chapters.Count, firstPosition, firstPosition + chapters.Count - 1,
            chapters.Count == 0 ? null : selector(chapters[0]), chapters.Count == 0 ? null : selector(chapters[^1]));
        return chapters;
    }

    private static HtmlDocument GetContent(EpubBook epubBook, EpubChapter epubChapter)
    {
        var chapter = new HtmlDocument();

        var book = SliceBook(epubBook, epubChapter);
        var startNode = string.IsNullOrWhiteSpace(epubChapter.HashLocation) ? book.DocumentNode : book.QuerySelector($"#{epubChapter.HashLocation}");
        var needStop = false;

        var layer = (startNode.ParentNode ?? startNode).CloneNode(false);
        do
        {
            var clone = CloneNode(startNode, epubChapter.Next?.HashLocation, ref needStop);
            if (clone != null)
            {
                layer.AppendChild(clone);
            }

            do
            {
                if (startNode.NextSibling == null)
                {
                    if (startNode.ParentNode == null || startNode.ParentNode.Name == "#document")
                    {
                        startNode = null;
                    }
                    else
                    {
                        var layerClone = layer.CloneNode(true);
                        layer = startNode.ParentNode.CloneNode(false);
                        layer.AppendChild(layerClone);
                        startNode = startNode.ParentNode;
                    }
                }
                else
                {
                    startNode = startNode.NextSibling;
                    break;
                }
            } while (startNode != null);
        } while (startNode != null && !needStop);

        chapter.DocumentNode.AppendChild(layer);

        return chapter;
    }

    private static HtmlNode CloneNode(HtmlNode node, string stopId, ref bool needStop)
    {
        if (!string.IsNullOrWhiteSpace(stopId) && node.Name != "#document" && node.Id == stopId)
        {
            needStop = true;
            return null;
        }

        if (!node.HasChildNodes)
        {
            return node.CloneNode(true);
        }

        var parent = node.CloneNode(false);

        foreach (var child in node.ChildNodes)
        {
            var clone = CloneNode(child, stopId, ref needStop);

            if (clone != null)
            {
                parent.ChildNodes.Add(clone);
            }

            if (needStop)
            {
                return parent;
            }
        }

        return parent;
    }

    public abstract Task<Book> Get(Uri url);

    /// <summary>
    /// Быстрая карточка при включённом NoChapters. По умолчанию сохраняет обычное поведение загрузчика;
    /// отдельные сайты могут отложить необязательные сетевые метаданные до полной загрузки.
    /// </summary>
    public virtual Task<Book> GetPreview(Uri url) => Get(url);

    public virtual Task Init()
    {
        Config.Client.DefaultRequestVersion = HttpVersion.Version20;
        Config.Client.DefaultRequestHeaders.Add("User-Agent", "Mozilla/5.0 (Macintosh; Intel Mac OS X 10_15_7) AppleWebKit/605.1.15 (KHTML, like Gecko) Version/15.0 Safari/605.1.15");
        Config.Client.DefaultRequestHeaders.Add("Accept", "text/html,application/xhtml+xml,application/xml;q=0.9,*/*;q=0.8");
        Config.Client.DefaultRequestHeaders.Add("Accept-Language", "ru");
        Config.Client.DefaultRequestHeaders.Add("Accept-Encoding", "gzip, deflate, br");

        return Task.CompletedTask;
    }

    public virtual void Dispose()
    {
        Config?.Dispose();
    }
}
