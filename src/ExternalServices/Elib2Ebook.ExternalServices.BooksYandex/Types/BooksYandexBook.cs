using System.Text.Json.Serialization;

namespace Elib2Ebook.ExternalServices.BooksYandex.Types;

public abstract class BookmateBookBase
{
    [JsonPropertyName("uuid")]
    public string UUID { get; set; }

    [JsonPropertyName("annotation")]
    public string Annotation { get; set; }

    [JsonPropertyName("cover")]
    public BooksYandexCover Cover { get; set; }

    [JsonPropertyName("title")]
    public string Title { get; set; }

    [JsonPropertyName("language")]
    public string Language { get; set; }

    [JsonPropertyName("linked_book_uuids")]
    public string[] LinkedBooks { get; set; }

    [JsonPropertyName("linked_audiobook_uuids")]
    public string[] LinkedAudio { get; set; }

    [JsonPropertyName("source_type")]
    public string SourceType { get; set; }

    public abstract BooksYandexAuthor GetAuthor();
}

public class BooksYandexBook : BookmateBookBase
{
    [JsonPropertyName("authors")]
    [JsonConverter(typeof(BooksYandexAuthorsConverter))]
    public BooksYandexAuthor[] Authors { get; set; }

    [JsonPropertyName("narrators")]
    [JsonConverter(typeof(BooksYandexAuthorsConverter))]
    public BooksYandexAuthor[] Narrators { get; set; }

    [JsonPropertyName("duration")]
    public double? DurationSeconds { get; set; }

    [JsonPropertyName("authors_objects")]
    public BooksYandexAuthor[] AuthorsObjects { get; set; }

    public override BooksYandexAuthor GetAuthor()
    {
        return AuthorsObjects?.FirstOrDefault(author => !string.IsNullOrWhiteSpace(author?.Name))
            ?? Authors?.FirstOrDefault(author => !string.IsNullOrWhiteSpace(author?.Name));
    }
}

public class BookmateComic : BookmateBookBase
{
    [JsonPropertyName("authors")]
    [JsonConverter(typeof(BooksYandexAuthorsConverter))]
    public BooksYandexAuthor[] Authors { get; set; }

    [JsonPropertyName("authors_objects")]
    public BooksYandexAuthor[] AuthorsObjects { get; set; }

    public override BooksYandexAuthor GetAuthor()
    {
        return AuthorsObjects?.FirstOrDefault(author => !string.IsNullOrWhiteSpace(author?.Name))
            ?? Authors?.FirstOrDefault(author => !string.IsNullOrWhiteSpace(author?.Name));
    }
}
