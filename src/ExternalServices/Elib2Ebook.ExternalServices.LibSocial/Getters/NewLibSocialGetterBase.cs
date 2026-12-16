using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Elib2Ebook.Domain.Book;
using Elib2Ebook.Domain.Common;
using Elib2Ebook.DomainServices.Configs;
using Elib2Ebook.DomainServices.Extensions;
using Elib2Ebook.DomainServices.Getters;
using Elib2Ebook.ExternalServices.LibSocial.Types.SocialLib;
using HtmlAgilityPack;
using HtmlAgilityPack.CssSelectors.NetCore;
using Microsoft.Extensions.Logging;

namespace Elib2Ebook.ExternalServices.LibSocial.Getters;

public abstract class NewLibSocialGetterBase(BookGetterConfig config) : SinglePassGetterBase(config)
{
    private Uri AuthHost => LibSocialOAuth.AuthOrigin(SystemUrl.IdnHost);

    private Uri ApiHost => LibSocialOAuth.ApiOrigin(SystemUrl.IdnHost);

    private static Uri BaseImageHost => new("https://cover.imglib.info/");

    protected virtual Uri ImagesHost => BaseImageHost;

    private const string ALPHABET_BASE = "ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz0123456789";
    private const string ALPHABET_CHALLENGE = ALPHABET_BASE + "-_";

    protected abstract int SiteId { get; }

    private static readonly Dictionary<string, string> RecursiveTag = new()
    {
        {
            "paragraph", "p"
        },
        {
            "orderedList", "ol"
        },
        {
            "bulletList", "ul"
        },
        {
            "listItem", "li"
        },
        {
            "blockquote", "blockquote"
        },
    };

    private static readonly Dictionary<string, string> InlineTag = new()
    {
        {
            "horizontalRule", "<hr />"
        },
        {
            "hardBreak", "<br />"
        },
    };

    private static readonly Dictionary<string, string> MarkTag = new()
    {
        {
            "italic", "i"
        },
        {
            "bold", "b"
        },
        {
            "underline", "u"
        },
    };

    public override async Task Init()
    {
        await base.Init();

        Config.Client.DefaultRequestHeaders.Remove("Site-Id");
        Config.Client.DefaultRequestHeaders.Add("Site-Id", SiteId.ToString());
        Config.Client.DefaultRequestHeaders.Add("Referer", SystemUrl.ToString());

        try
        {
            var timeZoneId = TimeZoneInfo.Local.Id;
            Config.Client.DefaultRequestHeaders.Remove("Client-Time-Zone");
            Config.Client.DefaultRequestHeaders.Add("Client-Time-Zone", timeZoneId);
        }
        catch (TimeZoneNotFoundException)
        {
            // Игнорируем: таймзона влияет только на аналитические метрики сайта
        }
        catch (InvalidTimeZoneException)
        {
            // Игнорируем: таймзона влияет только на аналитические метрики сайта
        }
    }

    private static string Challenge(string str)
    {
        var bytes = SHA256.HashData(Encoding.UTF8.GetBytes(str).AsSpan(0, Encoding.UTF8.GetByteCount(str)));
        var result = string.Empty;

        for (var t = 0; t < bytes.Length; t += 3)
        {
            result += ALPHABET_CHALLENGE[bytes[t] >> 2];
            result += ALPHABET_CHALLENGE[(bytes[t] & 3) << 4 | bytes[t + 1] >> 4];
            result += ALPHABET_CHALLENGE[(bytes[t + 1] & 15) << 2 | (t + 2 < bytes.Length ? bytes[t + 2] : 0) >> 6];
            result += ALPHABET_CHALLENGE[(t + 2 < bytes.Length ? bytes[t + 2] : 0) & 63];
        }

        return (bytes.Length % 3) switch
        {
            2 => result[..^1],
            1 => result[..^2],
            _ => result
        };
    }

    private static string GetRandom(int length)
    {
        return Enumerable
            .Repeat(0, length)
            .Aggregate(string.Empty, (c, _) => c + ALPHABET_BASE[new Random().Next(ALPHABET_BASE.Length)]);
    }

    public override async Task Authorize()
    {
        if (Config.Options.SiteSession is { } browserSession)
        {
            if (!LibSocialOAuth.MatchesSession(browserSession, SystemUrl))
                throw new InvalidOperationException("Сохранённый сеанс предназначен для другого сайта. Выберите аккаунт заново.");
            await LibSocialOAuth.ValidateProfileAsync(Config.Client, SystemUrl.IdnHost, browserSession.AccessToken, Config.CancellationToken);
            Config.Client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", browserSession.AccessToken);
            return;
        }
        if (!Config.HasCredentials)
        {
            return;
        }

        var secret = GetRandom(128);
        var state = GetRandom(40);
        var redirectUri = SystemUrl.MakeRelativeUri("/ru/front/auth/oauth/callback");

        var challenge = Challenge(secret);
        var challengeUrl = AuthHost.MakeRelativeUri(
            $"/auth/oauth/authorize?scope=&client_id=1&response_type=code&redirect_uri={redirectUri}&state={state}&code_challenge={challenge}&code_challenge_method=S256&prompt=consent&iframe=false");

        var loginPage = await Config.Client.GetHtmlDocWithTriesAsync(challengeUrl);
        var loginForm = loginPage.QuerySelectorAll("form").FirstOrDefault(form => IsPostForm(form) && IsLoginForm(form));
        if (loginForm != null)
            GetAuthFormUri(loginForm.GetAttributeValue("action", string.Empty));

        var tokenInput = (loginForm ?? loginPage.DocumentNode).QuerySelector("input[name=_token]");
        if (tokenInput == null)
        {
            throw new Exception("Не удалось получить csrf токен формы авторизации сайта (возможно, заблокировал DDoS-Guard)");
        }

        var payload = new Dictionary<string, string>
        {
            {
                "_token", tokenInput.Attributes["value"].Value
            },
            {
                "login", Config.Options.Login
            },
            {
                "password", Config.Options.Password
            },
        };

        var altchaWidget = loginForm?.QuerySelector("altcha-widget");
        if (altchaWidget != null)
        {
            var fieldName = altchaWidget.GetAttributeValue("name", "altcha");
            if (string.IsNullOrWhiteSpace(fieldName) || fieldName.Length > 128 ||
                fieldName.Any(character => !char.IsAsciiLetterOrDigit(character) && character is not '_' and not '-' and not '.') ||
                payload.Keys.Contains(fieldName, StringComparer.OrdinalIgnoreCase))
                throw new Exception("Сайт вернул некорректное поле проверки формы входа.");

            var verificationUrl = GetAuthFormUri(altchaWidget.GetAttributeValue("challengeurl", string.Empty));
            Config.Logger.LogInformation("Выполняю проверку формы входа LibSocial");
            payload[fieldName] = await LibSocialAltcha.CreatePayloadForSiteAsync(Config, verificationUrl, SystemUrl.IdnHost);
        }

        await Config.Client.PostHtmlDocWithTriesAsync(AuthHost.MakeRelativeUri("/auth/login"), new FormUrlEncodedContent(payload));
        var login = await Config.Client.GetHtmlDocWithTriesAsync(challengeUrl);
        if (login.QuerySelector(".g-recaptcha") != null)
        {
            throw new Exception("Авторизация заблокирована капчей. Укажите --flare с адресом FlareSolverr");
        }

        var error = login.QuerySelector(".form-field__error");
        if (error != null && !string.IsNullOrWhiteSpace(error.InnerText))
        {
            // Текст ответа может повторять отправленные данные; не включаем его в журнал.
            throw new Exception("Сайт отклонил форму входа. Проверьте вход на сайте в браузере и повторите скачивание.");
        }

        var postForms = login.QuerySelectorAll("form").Where(IsPostForm).ToList();
        var postForm = postForms.FirstOrDefault(IsOAuthConfirmationForm);
        if (postForm == null)
        {
            if (postForms.Any(IsLoginForm))
                throw new Exception("Сайт снова показал форму входа: авторизация не завершена. Попробуйте войти на сайт в браузере и повторить скачивание.");
            throw new Exception("Сайт не вернул форму подтверждения OAuth: авторизация не завершена.");
        }

        // Данные формы, включая CSRF, разрешено отправлять только серверу авторизации.
        var confirmationUrl = GetAuthFormUri(postForm.GetAttributeValue("action", string.Empty));
        payload = postForm
            .QuerySelectorAll("input[type=hidden]")
            .ToDictionary(input => input.Attributes["name"].Value, input => input.Attributes["value"].Value);

        using var authorize = await Config.Client.PostAsync(confirmationUrl, new FormUrlEncodedContent(payload));
        if ((int)authorize.StatusCode == 419)
        {
            throw new Exception("Авторизация отклонена (код 419). Обычно это означает истекший CSRF токен или необходимость пройти капчу. Попробуйте указать --flare");
        }

        var authCode = authorize.RequestMessage?.RequestUri?.GetQueryParameter("code");
        if (string.IsNullOrWhiteSpace(authCode))
        {
            // Без кода сначала сохраняем HTTP-причину отказа. Если код уже выдан,
            // оставляем прежний обмен, независимо от ответа страницы callback.
            authorize.EnsureDownloadSuccess();
            throw new Exception("Сайт не завершил авторизацию: код подтверждения не получен.");
        }

        using var tokenResponse = await Config.Client.PostAsync(
            ApiHost.MakeRelativeUri("/api/auth/oauth/token"),
            JsonContent.Create(
                new
                {
                    grant_type = "authorization_code",
                    client_id = 1,
                    redirect_uri = redirectUri,
                    code_verifier = secret,
                    code = authCode
                }));

        if (tokenResponse == null)
        {
            throw new Exception("Не удалось получить ответ от сайта при запросе access token");
        }

        if (tokenResponse.StatusCode != HttpStatusCode.OK)
        {
            // Не включаем тело ответа с возможными токенами и реквизитами в исключение.
            tokenResponse.EnsureDownloadSuccess();
            throw new Exception($"Сайт не выдал access token. Код {(int)tokenResponse.StatusCode} ({tokenResponse.StatusCode}).");
        }

        var token = await tokenResponse.Content.ReadFromJsonAsync<LibSocialToken>();
        if (token == null || string.IsNullOrWhiteSpace(token.AccessToken))
        {
            throw new Exception("Сайт не вернул access token. Проверьте корректность логина и пароля");
        }

        Config.Client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token.AccessToken);
        Config.Logger.LogInformation("Успешно авторизовались");
    }

    private static bool IsPostForm(HtmlNode form)
        => string.Equals(form.GetAttributeValue("method", string.Empty), "post", StringComparison.OrdinalIgnoreCase);

    private bool IsLoginForm(HtmlNode form)
    {
        if (form.QuerySelectorAll("input").Any(input =>
                string.Equals(input.GetAttributeValue("type", string.Empty), "password", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(input.GetAttributeValue("name", string.Empty), "password", StringComparison.OrdinalIgnoreCase)))
            return true;

        return Uri.TryCreate(AuthHost, form.GetAttributeValue("action", string.Empty), out var action) &&
               string.Equals(Uri.UnescapeDataString(action.AbsolutePath).TrimEnd('/'), "/auth/login", StringComparison.OrdinalIgnoreCase);
    }

    private bool IsOAuthConfirmationForm(HtmlNode form)
    {
        if (IsLoginForm(form) || form.QuerySelector("input[type=hidden][name=_token]") == null)
            return false;

        // На странице могут быть формы выхода, настроек или дополнительной проверки.
        // CSRF сам по себе не означает подтверждение OAuth. Точный endpoint может меняться.
        return Uri.TryCreate(AuthHost, form.GetAttributeValue("action", string.Empty), out var action) &&
               Uri.UnescapeDataString(action.AbsolutePath).StartsWith("/auth/oauth/", StringComparison.OrdinalIgnoreCase);
    }

    private Uri GetAuthFormUri(string value)
    {
        if (string.IsNullOrWhiteSpace(value) || !Uri.TryCreate(AuthHost, value, out var uri) ||
            uri.Scheme != Uri.UriSchemeHttps || uri.Port != 443 || !string.IsNullOrEmpty(uri.UserInfo) ||
            !string.Equals(uri.IdnHost, AuthHost.IdnHost, StringComparison.OrdinalIgnoreCase))
            throw new Exception("Сайт вернул недопустимый адрес формы авторизации.");

        return uri;
    }

    protected override string GetId(Uri url)
    {
        var id = url.GetSegment(2);
        return id is "book" or "read" or "manga" ? url.GetSegment(3) : id;
    }

    public override async Task<Book> Get(Uri url)
    {
        var bid = url.GetQueryParameter("bid");
        var details = await GetBookDetails(url);

        var book = new Book(url)
        {
            Title = string.IsNullOrWhiteSpace(details.Data.RusName) ? details.Data.Name : details.Data.RusName,
            Author = GetAuthor(details),
            CoAuthors = GetCoAuthors(details),
            Annotation = GetDescription(details).DocumentNode.InnerHtml,
            Cover = await GetCover(details)
        };

        return await CompleteBookAsync(book, () => FillChapters(details, bid));
    }

    private async Task<RanobeLibBookDetails> GetBookDetails(Uri url)
    {
        url = ApiHost
            .AppendSegment("api/manga/" + GetId(url))
            .AppendQueryParameter("fields[]", "background")
            .AppendQueryParameter("fields[]", "teams")
            .AppendQueryParameter("fields[]", "authors")
            .AppendQueryParameter("fields[]", "summary")
            .AppendQueryParameter("fields[]", "chap_count");

        using var response = await Config.Client.GetWithTriesAsync(url);
        if (response == null)
        {
            throw new Exception("Не удалось получить ответ от сайта при загрузке информации о книге");
        }

        response.EnsureDownloadSuccess();
        var details = await response.Content.ReadFromJsonAsync<RanobeLibBookDetails>(cancellationToken: Config.CancellationToken);
        if (details?.Data == null || string.IsNullOrWhiteSpace(details.Data.SlugUrl))
            throw new InvalidOperationException($"{SystemUrl.Host} не вернул данные карточки книги; проверьте доступ и ссылку.");
        Config.Logger.LogDebug("LibSocial: карточка получена; лицензирована={Licensed}.", details.Data.IsLicensed);
        return details;
    }

    private async Task<IEnumerable<SocialLibBookChapter>> GetToc(RanobeLibBookDetails book, string bid)
    {
        var url = ApiHost.MakeRelativeUri($"/api/manga/{book.Data.SlugUrl}/chapters");

        Config.Logger.LogInformation("Загружаю оглавление");

        using var response = await Config.Client.GetWithTriesAsync(url);
        if (response == null)
        {
            throw new Exception("Не удалось получить ответ от сайта при загрузке оглавления");
        }

        response.EnsureDownloadSuccess();
        var result = await response.Content.ReadFromJsonAsync<SocialLibBookChapters>(cancellationToken: Config.CancellationToken);
        if (result?.Chapters == null)
            throw new InvalidOperationException($"{SystemUrl.Host} не вернул список глав в ожидаемом формате.");
        Config.Logger.LogDebug("LibSocial: оглавление содержит {Count} глав; ветка указана={Branch}.",
            result.Chapters.Count, !string.IsNullOrWhiteSpace(bid));
        if (result.Chapters.Count == 0)
        {
            var message = $"{SystemUrl.Host} вернул пустое оглавление (0 глав).";
            if (book.Data.IsLicensed)
                throw new SiteAccessException(SiteAccessReason.AccessDenied,
                    message + " В карточке отмечена лицензия; публикация глав может быть ограничена правообладателем.");
            throw new InvalidOperationException(message + " Главы могут быть сняты с публикации или недоступны без входа.");
        }
        return SliceToc(WhereBranchIdEqualTo(result.Chapters, bid), c => c.Name);
    }

    private List<SocialLibBookChapter> WhereBranchIdEqualTo(List<SocialLibBookChapter> chapters, string bid)
    {
        if (!string.IsNullOrWhiteSpace(bid))
        {
            var result = new List<SocialLibBookChapter>();

            foreach (var chapter in chapters)
            {
                var branches = chapter.Branches switch
                {
                    JsonArray a => a.Deserialize<List<SocialLibChapterBranch>>(),
                    JsonObject o => o.Deserialize<Dictionary<string, SocialLibChapterBranch>>().Select(d => d.Value).ToList(),
                    _ => throw new ArgumentException($"Неизвестный тип {chapter.Branches}"),
                };

                if (branches.Any(b => b.BranchId.ToString() == bid))
                {
                    result.Add(chapter);
                }
            }

            return result;
        }

        return chapters;
    }

    private Author GetAuthor(RanobeLibBookDetails details)
    {
        var author = details.Data.Authors.FirstOrDefault();
        return author == null ? new Author("Ranobelib") : new Author(author.Name, SystemUrl.MakeRelativeUri($"/ru/people/{author.SlugUrl}"));
    }

    private IEnumerable<Author> GetCoAuthors(RanobeLibBookDetails details)
    {
        return details.Data.Authors
            .Skip(1)
            .Select(author => new Author(author.Name, SystemUrl.MakeRelativeUri($"/ru/people/{author.SlugUrl}"))).ToList();
    }

    private Task<TempFile> GetCover(RanobeLibBookDetails details)
    {
        return !string.IsNullOrWhiteSpace(details.Data.Cover.Default) ? SaveImage(details.Data.Cover.Default.AsUri()) : Task.FromResult(default(TempFile));
    }

    private async Task<IEnumerable<Chapter>> FillChapters(RanobeLibBookDetails book, string bid)
    {
        var result = new List<Chapter>();
        if (Config.Options.NoChapters)
        {
            return result;
        }

        foreach (var socialChapter in await GetToc(book, bid))
        {
            var title = socialChapter.Name.ReplaceNewLine();
            Config.Logger.LogInformation($"Загружаю главу {title.CoverQuotes()}");

            var chapter = new Chapter
            {
                Title = title,
            };

            var chapterDoc = await GetChapter(book, socialChapter, bid);
            chapter.Images = await GetImages(chapterDoc, ImagesHost);
            chapter.Content = chapterDoc.DocumentNode.InnerHtml;

            result.Add(chapter);
        }

        return result;
    }

    private async Task<HtmlDocument> GetChapter(RanobeLibBookDetails book, SocialLibBookChapter chapter, string bid)
    {
        var uri = ApiHost.MakeRelativeUri($"/api/manga/{book.Data.SlugUrl}/chapter?number={chapter.Number}&volume={chapter.Volume}");
        if (!string.IsNullOrWhiteSpace(bid))
        {
            uri = uri.AppendQueryParameter("branch_id", bid);
        }

        var chapterResponse = await Config.Client.GetFromJsonWithTriesAsync<SocialLibBookChapterResponse>(uri, TimeSpan.FromSeconds(30));
        return ResponseToHtmlDoc(chapterResponse.Data);
    }

    protected StringBuilder AsHtml(SocialLibChapterAttachment[] attachments, IEnumerable<SocialLibChapterContent> contents)
    {
        var sb = new StringBuilder();

        foreach (var content in contents)
        {
            if (RecursiveTag.TryGetValue(content.Type, out var tag))
            {
                sb.Append(AsHtml(attachments, content.Content).ToString().CoverTag(tag));
                continue;
            }

            if (InlineTag.TryGetValue(content.Type, out tag))
            {
                sb.Append(tag);
                continue;
            }

            switch (content.Type)
            {
                case "heading":
                    var level = content.Attrs.GetValueOrDefault("level");
                    var headingContent = AsHtml(attachments, content.Content).ToString();

                    if (content.Attrs.TryGetValue("textAlign", out var alignAttr))
                    {
                        if (alignAttr.ToString() == "center")
                        {
                            headingContent = headingContent.CoverTag("center");
                        }
                        else
                        {
                            Config.Logger.LogInformation($"Неизвестное значения атрибута textAlign - {alignAttr}");
                        }
                    }

                    sb.Append(headingContent.CoverTag("h" + (level?.ToString() ?? "4")));
                    continue;
                case "text":
                {
                    var text = content.Text.HtmlEncode();

                    foreach (var mark in content.Marks)
                    {
                        if (MarkTag.TryGetValue(mark.Type, out tag))
                        {
                            text = text.CoverTag(tag);
                        }
                        else
                        {
                            Config.Logger.LogInformation($"Неизвестный тип форматирования - {mark.Type}");
                        }
                    }

                    sb.Append(text);
                    continue;
                }
                case "image":
                {
                    if (content.Attrs.TryGetValue("images", out var images))
                    {
                        foreach (var image in images.Deserialize<Dictionary<string, string>[]>())
                        {
                            if (!image.TryGetValue("image", out var imageId))
                            {
                                continue;
                            }

                            var attachment = attachments.FirstOrDefault(a => a.Name == imageId);
                            if (attachment == null)
                            {
                                continue;
                            }

                            sb.Append($"<img src=\"{attachment.Url}\" />");
                        }
                    }

                    continue;
                }
                default:
                    Config.Logger.LogInformation($"Неизвестный тип - {content.Type}");
                    break;
            }
        }

        return sb;
    }

    private HtmlDocument GetDescription(RanobeLibBookDetails details)
    {
        return details.Data.Summary switch
        {
            JsonValue e => e.GetValue<string>().AsHtmlDoc(),
            JsonObject o => AsHtml([], o.Deserialize<SocialLibChapterContent>().Content).AsHtmlDoc(),
            _ => throw new Exception("Неизвестный тип"),
        };
    }

    protected abstract HtmlDocument ResponseToHtmlDoc(SocialLibBookChapter chapterResponse);
}
