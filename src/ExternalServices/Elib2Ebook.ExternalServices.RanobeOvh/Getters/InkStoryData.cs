using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using HtmlAgilityPack;

namespace Elib2Ebook.ExternalServices.RanobeOvh.Getters;

/// <summary>Читает только литералы данных TanStack SSR, никогда не исполняет JavaScript страницы.</summary>
internal static class InkStoryData
{
    public static string String(HtmlDocument document, string property)
    {
        var source = Source(document);
        var match = Matches(source, @"\b" + Regex.Escape(property) + ":\"").FirstOrDefault();
        return match == null ? null : new Reader(source, source.IndexOf(':', match.Index) + 1).Read()?.GetValue<string>();
    }

    public static JsonArray Array(HtmlDocument document, string property)
    {
        var source = Source(document);
        var match = Matches(source, @"\b" + Regex.Escape(property) + @":\$R\[\d+\]=\[").FirstOrDefault();
        if (match == null) throw Invalid($"не вернул список «{property}»");
        return new Reader(source, source.IndexOf(':', match.Index) + 1).Read() as JsonArray
            ?? throw Invalid($"вернул неверный список «{property}»");
    }

    public static JsonObject Chapter(HtmlDocument document, string id)
    {
        var source = Source(document);
        foreach (var match in Matches(source, @"\$R\[\d+\]=\{id:" + Regex.Escape(JsonSerializer.Serialize(id)) + @"[,}]"))
        {
            var value = new Reader(source, match.Index).Read() as JsonObject;
            if (value?.ContainsKey("pages") == true) return value;
        }
        throw Invalid("не вернул страницы запрошенной главы; возможно, требуется вход или доступ к этой главе");
    }

    private static string Source(HtmlDocument document)
    {
        var source = document.GetElementbyId("$tsr-stream-barrier")?.InnerHtml;
        if (string.IsNullOrWhiteSpace(source))
            throw Invalid("не вернул данные книги. Возможно, сайт требует вход или проверку браузера");
        if (source.Length > 8 * 1024 * 1024) throw Invalid("вернул слишком большой блок данных");
        return source;
    }

    internal static InvalidOperationException Invalid(string reason) => new($"InkStory {reason}. Неполная книга не будет сохранена.");

    private static IEnumerable<Match> Matches(string source, string expression)
    {
        var position = 0;
        var quote = '\0';
        foreach (Match match in Regex.Matches(source, expression))
        {
            for (; position < match.Index; position++)
            {
                var c = source[position];
                if (quote != '\0')
                {
                    if (c == '\\') position++;
                    else if (c == quote) quote = '\0';
                }
                else if (c is '\'' or '"' or '`') quote = c;
            }
            if (quote == '\0') yield return match;
        }
    }

    private sealed class Reader(string source, int start)
    {
        private int _position = start;
        private int _values;
        private int _copiedNodes;
        private long _copiedCharacters;
        private readonly Dictionary<int, JsonNode> _references = [];

        public JsonNode Read()
        {
            try
            {
                var result = Value(0);
                Space();
                if (_position < source.Length && source[_position] is not (',' or '}' or ']' or ')' or ';')) throw new FormatException();
                return result;
            }
            catch (Exception ex) when (ex is FormatException or JsonException or OverflowException or ArgumentException)
            {
                throw Invalid("изменил формат данных страницы");
            }
        }

        private JsonNode Value(int depth)
        {
            Space();
            if (depth > 64 || ++_values > 200000 || _position >= source.Length) throw new FormatException();
            if (Take("$R["))
            {
                var index = Digits();
                Expect(']');
                Space();
                if (Take("="))
                {
                    var value = Value(depth + 1);
                    if (!_references.TryAdd(index, Clone(value))) throw new FormatException();
                    return value;
                }
                return _references.TryGetValue(index, out var saved) ? Clone(saved) : throw new FormatException();
            }
            if (Take("!0")) return JsonValue.Create(true);
            if (Take("!1")) return JsonValue.Create(false);
            if (Take("null") || Take("void 0")) return null;
            if (Take("true")) return JsonValue.Create(true);
            if (Take("false")) return JsonValue.Create(false);
            if (source[_position] == '"') return JsonValue.Create(Text());
            if (Take("["))
            {
                var result = new JsonArray();
                Space();
                if (Take("]")) return result;
                do { result.Add(Value(depth + 1)); Space(); } while (Take(","));
                Expect(']');
                return result;
            }
            if (Take("{"))
            {
                var result = new JsonObject();
                Space();
                if (Take("}")) return result;
                do
                {
                    Space();
                    if (_position >= source.Length) throw new FormatException();
                    var key = source[_position] == '"' ? Text() : Key();
                    Space(); Expect(':');
                    if (result.ContainsKey(key)) throw new FormatException();
                    result.Add(key, Value(depth + 1));
                    Space();
                } while (Take(","));
                Expect('}');
                return result;
            }
            var begin = _position;
            while (_position < source.Length && (char.IsAsciiDigit(source[_position]) || source[_position] is '-' or '+' or '.' or 'e' or 'E')) _position++;
            if (begin == _position) throw new FormatException();
            return JsonNode.Parse(source[begin.._position]);
        }

        private string Text()
        {
            var begin = _position++;
            while (_position < source.Length)
            {
                var next = source[_position++];
                if (next == '\\') { if (_position >= source.Length) throw new FormatException(); _position++; }
                else if (next == '"') return JsonSerializer.Deserialize<string>(source[begin.._position]);
            }
            throw new FormatException();
        }

        // Общие ссылки в сериализованном графе не должны размножать данные без ограничения.
        // Бюджет учитывает именно развёрнутые копии, включая сохранённые значения references.
        private JsonNode Clone(JsonNode node)
        {
            var pending = new Stack<JsonNode>();
            pending.Push(node);
            while (pending.TryPop(out var item))
            {
                if (++_copiedNodes > 200000) throw new FormatException();
                if (item is JsonObject obj)
                    foreach (var pair in obj) { _copiedCharacters += pair.Key.Length; pending.Push(pair.Value); }
                else if (item is JsonArray array)
                    foreach (var child in array) pending.Push(child);
                else if (item is JsonValue value && value.TryGetValue<string>(out var text))
                    _copiedCharacters += text.Length;
                if (_copiedCharacters > 16 * 1024 * 1024) throw new FormatException();
            }
            return node?.DeepClone();
        }

        private string Key()
        {
            var begin = _position;
            while (_position < source.Length && (char.IsAsciiLetterOrDigit(source[_position]) || source[_position] is '_' or '$')) _position++;
            if (begin == _position) throw new FormatException();
            return source[begin.._position];
        }

        private int Digits()
        {
            var begin = _position;
            while (_position < source.Length && char.IsAsciiDigit(source[_position])) _position++;
            if (begin == _position) throw new FormatException();
            return int.Parse(source[begin.._position], System.Globalization.CultureInfo.InvariantCulture);
        }

        private void Space() { while (_position < source.Length && char.IsWhiteSpace(source[_position])) _position++; }
        private void Expect(char c) { Space(); if (_position >= source.Length || source[_position++] != c) throw new FormatException(); }
        private bool Take(string text)
        {
            if (!source.AsSpan(_position).StartsWith(text, StringComparison.Ordinal)) return false;
            _position += text.Length;
            return true;
        }
    }
}
