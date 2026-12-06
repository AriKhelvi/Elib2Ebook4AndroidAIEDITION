using System.Text.Json.Serialization;

namespace Elib2Ebook.ExternalServices.Litres.Types.Response;

/// <summary>Публичная карточка издания; отсутствие art_type нельзя принимать за текстовую книгу.</summary>
internal sealed class LitresEditionMetadata
{
    [JsonPropertyName("id")]
    public long Id { get; set; }

    [JsonPropertyName("art_type")]
    public LitresArtTypeEnum? ArtType { get; set; }

    [JsonPropertyName("title")]
    public string Title { get; set; }

    [JsonPropertyName("url")]
    public string Url { get; set; }

    [JsonPropertyName("persons")]
    public LitresPerson<long>[] Persons { get; set; } = [];

    [JsonPropertyName("additional_info")]
    public LitresArtAdditionalInfo AdditionalInfo { get; set; }

    [JsonPropertyName("series")]
    public LitresSeriesMetadata[] Series { get; set; }

    [JsonPropertyName("linked_arts")]
    public LitresEditionMetadata[] LinkedArts { get; set; } = [];

    [JsonPropertyName("alternative_versions")]
    public LitresEditionReference[] AlternativeVersions { get; set; } = [];

    [JsonPropertyName("alternative_version")]
    public LitresEditionReference AlternativeVersion { get; set; }
}

internal sealed class LitresEditionReference
{
    [JsonPropertyName("id")]
    public long Id { get; set; }

    [JsonPropertyName("art_type")]
    public LitresArtTypeEnum? ArtType { get; set; }
}
