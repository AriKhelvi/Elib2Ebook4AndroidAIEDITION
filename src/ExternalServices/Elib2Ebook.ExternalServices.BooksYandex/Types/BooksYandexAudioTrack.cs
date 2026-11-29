using System.Text.Json.Serialization;

namespace Elib2Ebook.ExternalServices.BooksYandex.Types;

internal class BooksYandexAudioTrack
{
    [JsonPropertyName("title")]
    public string Title { get; set; }

    [JsonPropertyName("number")]
    public int? Number { get; set; }

    [JsonPropertyName("availability")]
    public string Availability { get; set; }

    [JsonPropertyName("url")]
    public BooksYandexAudioUrl Url { get; set; }

    [JsonPropertyName("duration")]
    public BooksYandexAudioDuration Duration { get; set; }

    [JsonPropertyName("offline")]
    public BooksYandexAudioOffline Offline { get; set; }
}

internal class BooksYandexAudioUrl
{
    [JsonPropertyName("m3u8")]
    public string Hls { get; set; }
}

internal class BooksYandexAudioDuration
{
    [JsonPropertyName("seconds")]
    public double? Seconds { get; set; }
}
