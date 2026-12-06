using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Elib2Ebook.Domain.Book;
using Elib2Ebook.DomainServices.Extensions;
using Elib2Ebook.DomainServices.Getters;
using Elib2Ebook.DomainServices.Misc;
using Elib2Ebook.ExternalServices.BooksYandex.Types;
using Microsoft.Extensions.Logging;

namespace Elib2Ebook.ExternalServices.BooksYandex.Getters;

public partial class BooksYandexBooksGetter
{
    private const int VariantPageSize = 20;
    private const int MaximumVariantPages = 100;
    private const int MaximumEditionChoices = 1000;

    public async Task<IReadOnlyList<BookEdition>> GetEditionsAsync(Uri url)
    {
        Config.CancellationToken.ThrowIfCancellationRequested();
        if (url is not { IsAbsoluteUri: true, IsDefaultPort: true } || url.UserInfo.Length != 0 ||
            url.Scheme is not ("https" or "http") || !IsSameUrl(url))
            throw new ArgumentException("Нужна ссылка на текстовую или аудиокнигу Яндекс Книг.", nameof(url));

        var path = url.GetSegment(1).ToLowerInvariant();
        var id = GetId(url);
        var originalKind = path == "audiobooks" ? BookContentKind.Audio : BookContentKind.Text;
        var original = await ReadEditionAsync(path, id);
        var originalType = originalKind == BookContentKind.Audio ? "AudioBook"
            : path == "serials" || original.SourceType == "serial" ? "TextSerial" : "TextBook";
        var editions = new List<BookEdition> { ToEdition(original, originalKind, isOriginal: true, path) };
        var seen = new HashSet<(BookContentKind Kind, string Id)> { (originalKind, id) };

        // Старые linked_* могут указывать на удалённую пользовательскую загрузку.
        // Источник выбора — актуальный список «Другие версии книги» веб-клиента.
        // Сохраняем исходную ссылку, но не обходим связи найденных вариантов повторно.
        var variants = await ReadEditionVariantsAsync(id, originalType, seen);
        foreach (var (kind, variantPath, variantId) in variants)
        {
            Config.CancellationToken.ThrowIfCancellationRequested();
            try
            {
                var details = await ReadEditionAsync(variantPath, variantId);
                editions.Add(ToEdition(details, kind, isOriginal: false, variantPath));
            }
            catch (HttpRequestException error) when (error.StatusCode == HttpStatusCode.NotFound)
            {
                Config.Logger.LogWarning("Яндекс Книги: связанное издание {Id} недоступно (HTTP 404) и не включено в выбор версий.", variantId);
            }
        }
        return editions;
    }

    private async Task<List<(BookContentKind Kind, string Path, string Id)>> ReadEditionVariantsAsync(
        string id, string originalType, HashSet<(BookContentKind Kind, string Id)> seen)
    {
        var rootField = originalType switch
        {
            "AudioBook" => "audioBook",
            "TextSerial" => "textSerial",
            _ => "textBook"
        };
        var operation = originalType + "Variants";
        var query = TextBookVariantsQuery.Replace("TextBookVariants", operation, StringComparison.Ordinal)
            .Replace("  textBook(uuid:", $"  {rootField}(uuid:", StringComparison.Ordinal)
            .Replace("\r\n", "\n", StringComparison.Ordinal);
        var result = new List<(BookContentKind Kind, string Path, string Id)>();
        var cursor = "";
        var seenCursors = new HashSet<string>(StringComparer.Ordinal) { cursor };

        for (var pageNumber = 0; pageNumber < MaximumVariantPages; pageNumber++)
        {
            Config.CancellationToken.ThrowIfCancellationRequested();
            using var request = new HttpRequestMessage(HttpMethod.Post, new Uri(SystemUrl, "/node-api/p-graphql/"))
            {
                Content = JsonContent.Create(new
                {
                    operationName = operation, variables = new { uuid = id, cursor, step = VariantPageSize }, query
                })
            };
            using var response = await Config.Client.SendAsync(request, Config.CancellationToken);
            response.EnsureDownloadSuccess();
            using var json = await JsonDocument.ParseAsync(await response.Content.ReadAsStreamAsync(Config.CancellationToken),
                cancellationToken: Config.CancellationToken);
            var root = json.RootElement;
            if (root.ValueKind != JsonValueKind.Object ||
                (root.TryGetProperty("errors", out var errors) &&
                 (errors.ValueKind != JsonValueKind.Array || errors.GetArrayLength() > 0)))
                throw new InvalidDataException("Яндекс Книги не вернули список версий. Попробуйте позже; устаревшие связи не будут подставлены вместо него.");

            var source = EditionObject(EditionObject(root, "data"), rootField);
            var sourceBook = EditionObject(source, "book");
            if (EditionString(source, "__typename") != originalType || EditionString(sourceBook, "initUuid") != id)
                throw new InvalidDataException("Яндекс Книги вернули список версий другого издания.");
            var variants = EditionObject(EditionObject(sourceBook, "relations"), "variants");
            if (!variants.TryGetProperty("page", out var page) || page.ValueKind != JsonValueKind.Array)
                throw new InvalidDataException("Яндекс Книги вернули некорректную страницу версий.");

            foreach (var item in page.EnumerateArray())
            {
                var type = EditionString(item, "__typename");
                var variantId = EditionString(EditionObject(item, "book"), "initUuid");
                if (string.IsNullOrWhiteSpace(variantId) || variantId.Any(character => !char.IsAsciiLetterOrDigit(character)))
                    throw new InvalidDataException("Яндекс Книги вернули некорректный идентификатор связанного издания.");
                // Комиксы входят в официальный union, но не в выбор текста и аудио.
                if (type == "ComicBook") continue;
                var (kind, variantPath) = type switch
                {
                    "TextBook" => (BookContentKind.Text, "books"),
                    "TextSerial" => (BookContentKind.Text, "serials"),
                    "AudioBook" => (BookContentKind.Audio, "audiobooks"),
                    _ => throw new InvalidDataException("Яндекс Книги вернули неизвестный тип связанного издания.")
                };
                if (!seen.Add((kind, variantId))) continue;
                if (seen.Count > MaximumEditionChoices)
                    throw new InvalidDataException("Яндекс Книги вернули слишком много версий. Неполный список не будет показан.");
                result.Add((kind, variantPath, variantId));
            }

            cursor = EditionString(variants, "cursor");
            if (cursor.Length == 0) return result;
            if (!seenCursors.Add(cursor))
                throw new InvalidDataException("Яндекс Книги повторили страницу версий. Неполный список не будет показан.");
        }
        throw new InvalidDataException("Яндекс Книги вернули слишком много страниц версий. Неполный список не будет показан.");
    }

    private static JsonElement EditionObject(JsonElement parent, string name)
        => parent.ValueKind == JsonValueKind.Object && parent.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.Object
            ? value : throw new InvalidDataException("Яндекс Книги вернули некорректные данные списка версий.");

    private static string EditionString(JsonElement parent, string name)
        => parent.ValueKind == JsonValueKind.Object && parent.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString() : throw new InvalidDataException("Яндекс Книги вернули некорректные данные списка версий.");

    private async Task<BooksYandexBook> ReadEditionAsync(string path, string id)
    {
        using var response = await ApiGetAsync($"/api/v5/{path}/{id}");
        if (response.StatusCode == HttpStatusCode.NotFound && path == "serials")
            return await ReadEditionAsync("books", id);
        response.EnsureDownloadSuccess();
        var metadata = await response.Content.ReadFromJsonAsync<BooksYandexResponse>(cancellationToken: Config.CancellationToken);
        var audio = path == "audiobooks";
        var details = audio ? metadata?.AudioBook : metadata?.Book;
        if (details == null || metadata.Comicbook != null || (audio ? metadata.Book : metadata.AudioBook) != null ||
            !string.Equals(details.UUID, id, StringComparison.Ordinal) || string.IsNullOrWhiteSpace(details.Title))
            throw new InvalidDataException("Яндекс Книги вернули карточку другого издания или некорректные данные версии.");
        return details;
    }

    private BookEdition ToEdition(BooksYandexBook details, BookContentKind kind, bool isOriginal, string path)
        => new(new Uri(SystemUrl, $"/{path}/{details.UUID}"), kind, details.Title)
        {
            Author = details.GetAuthor()?.Name,
            Narrators = (details.Narrators ?? []).Where(person => !string.IsNullOrWhiteSpace(person?.Name))
                .Select(person => person.Name).ToArray(),
            DurationSeconds = kind == BookContentKind.Audio ? AudioFiles.ValidDuration(details.DurationSeconds) : null,
            IsOriginal = isOriginal
        };

    // Документ TextBookVariants из официального веб-клиента, модуль 364502:
    // https://yastatic.net/s3/bookmate/frontend_next/_next/static/chunks/3zbkpadj0n1y-.js
    // Проверен 06.12.2026. Apollo добавляет __typename и печатает GraphQL в таком виде.
    // Сервер использует whitelist: нельзя удалять поля или менять имена фрагментов.
    private const string TextBookVariantsQuery = """
        query TextBookVariants($uuid: ID!, $cursor: String!, $step: Int) {
          textBook(uuid: $uuid) {
            book {
              initUuid
              relations {
                variants(cursor: $cursor, step: $step) {
                  ...FResourceVariantPageItems
                  __typename
                }
                __typename
              }
              __typename
            }
            __typename
          }
        }

        fragment FResourceVariantAvailability on Availability {
          ageRestriction {
            value
            name
            __typename
          }
          state {
            ... on Unavailable {
              reason
              __typename
            }
            ... on Available {
              full
              __typename
            }
            __typename
          }
          __typename
        }

        fragment FResourceVariantCover on Cover {
          url
          ratio
          backgroundColorHex
          __typename
        }

        fragment FResourceVariantPerson on Person {
          uuid
          name
          hidden
          __typename
        }

        fragment FResourceVariantBook on Book {
          initUuid
          name
          purchaseOffer {
            price
            currency
            availableInSubscriptionFrom
            __typename
          }
          cover {
            ...FResourceVariantCover
            __typename
          }
          authors {
            ...FResourceVariantPerson
            __typename
          }
          __typename
        }

        fragment FResourceVariantBookProgress on Progress {
          inLibrary
          finished
          progress
          __typename
        }

        fragment FResourceVariantAudiobookItem on AudioBook {
          availability {
            ...FResourceVariantAvailability
            __typename
          }
          book {
            auditory {
              total
              __typename
            }
            ...FResourceVariantBook
            __typename
          }
          narrators {
            ...FResourceVariantPerson
            __typename
          }
          progress {
            ...FResourceVariantBookProgress
            __typename
          }
          __typename
        }

        fragment FResourceVariantTextBookItem on TextBook {
          availability {
            ...FResourceVariantAvailability
            __typename
          }
          book {
            auditory {
              total
              __typename
            }
            ...FResourceVariantBook
            __typename
          }
          progress {
            ...FResourceVariantBookProgress
            __typename
          }
          __typename
        }

        fragment FResourceVariantTextSerialItem on TextSerial {
          episodes {
            total
            __typename
          }
          availability {
            ...FResourceVariantAvailability
            __typename
          }
          book {
            auditory {
              total
              __typename
            }
            ...FResourceVariantBook
            __typename
          }
          progress {
            ...FResourceVariantBookProgress
            __typename
          }
          __typename
        }

        fragment FResourceVariantComicBookItem on ComicBook {
          availability {
            ...FResourceVariantAvailability
            __typename
          }
          book {
            auditory {
              total
              __typename
            }
            ...FResourceVariantBook
            __typename
          }
          progress {
            ...FResourceVariantBookProgress
            __typename
          }
          __typename
        }

        fragment FResourceVariantPageItems on BookItems {
          cursor
          page {
            ... on AudioBook {
              ...FResourceVariantAudiobookItem
              __typename
            }
            ... on TextBook {
              ...FResourceVariantTextBookItem
              __typename
            }
            ... on TextSerial {
              ...FResourceVariantTextSerialItem
              __typename
            }
            ... on ComicBook {
              ...FResourceVariantComicBookItem
              __typename
            }
            __typename
          }
          __typename
        }
        """;
}
