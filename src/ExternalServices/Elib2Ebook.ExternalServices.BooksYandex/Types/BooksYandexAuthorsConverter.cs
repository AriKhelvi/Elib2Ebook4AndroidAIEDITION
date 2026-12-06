using System.Text.Json;
using System.Text.Json.Serialization;

namespace Elib2Ebook.ExternalServices.BooksYandex.Types;

/// <summary>
/// API Яндекс Книг возвращает авторов и чтецов строкой либо массивом объектов.
/// Строку не разбиваем по запятым: они могут быть частью имени.
/// </summary>
public sealed class BooksYandexAuthorsConverter : JsonConverter<BooksYandexAuthor[]>
{
    public override BooksYandexAuthor[] Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        if (reader.TokenType == JsonTokenType.String)
        {
            var name = reader.GetString();
            return string.IsNullOrWhiteSpace(name) ? [] : [new BooksYandexAuthor { Name = name }];
        }

        if (reader.TokenType == JsonTokenType.StartArray)
            return JsonSerializer.Deserialize<BooksYandexAuthor[]>(ref reader, options);

        throw new JsonException("Яндекс Книги вернули авторов или чтецов в неизвестном формате.");
    }

    public override void Write(Utf8JsonWriter writer, BooksYandexAuthor[] value, JsonSerializerOptions options)
        => JsonSerializer.Serialize(writer, value, options);
}
