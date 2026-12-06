using System.Text.Json;
using System.Text.Json.Serialization;

namespace Elib2Ebook.ExternalServices.Litres.Types.Response;

internal sealed class LitresSeriesMetadata
{
    [JsonPropertyName("id")] public long Id { get; set; }
    [JsonPropertyName("name")] public string Name { get; set; }
    [JsonPropertyName("url")] public string Url { get; set; }
    [JsonPropertyName("arts_count")] public int? ArtsCount { get; set; }
    [JsonPropertyName("art_order")] public JsonElement ArtOrder { get; set; }
    [JsonPropertyName("sequence_number")] public string SequenceNumber { get; set; }
}

internal sealed class LitresSeriesEnvelope<T>
{
    [JsonPropertyName("payload")] public LitresSeriesPayload<T> Payload { get; set; }
}

internal sealed class LitresSeriesPayload<T>
{
    [JsonPropertyName("data")] public T Data { get; set; }
    [JsonPropertyName("pagination")] public LitresSeriesPagination Pagination { get; set; }
}

internal sealed class LitresSeriesPagination
{
    [JsonPropertyName("next_page")] public string NextPage { get; set; }
}
