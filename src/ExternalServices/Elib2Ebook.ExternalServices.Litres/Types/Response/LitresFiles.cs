using System.Text.Json.Serialization;

namespace Elib2Ebook.ExternalServices.Litres.Types.Response;

internal class LitresFiles
{
    [JsonPropertyName("file_type")]
    public string FileType { get; set; }

    [JsonPropertyName("files")]
    public LitresFile[] Files { get; set; }
}
