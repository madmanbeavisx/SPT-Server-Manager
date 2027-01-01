using System.Text;
using System.Text.Json;

namespace Manager.Core.Files;

/// <summary>Changes one value in the text of a JSON file, and leaves everything else in it as it is, also comments.</summary>
internal static class JsonText
{
    /// <summary>Throws a <see cref="JsonException"/> if the text is not a JSON object.</summary>
    /// <param name="path">The names that lead to the value. What is missing on the way is added.</param>
    /// <param name="value">As JSON.</param>
    public static string With(string text, IReadOnlyList<string> path, string value)
    {
        var bytes = Encoding.UTF8.GetBytes(text);
        var lineEnd = text.Contains("\r\n") ? "\r\n" : "\n";
        var reader = new Utf8JsonReader(bytes, new JsonReaderOptions { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true });
        if (!reader.Read() || reader.TokenType != JsonTokenType.StartObject) throw new JsonException("This is not a JSON object.");

        for (var level = 0; ; level++)
        {
            var inside = (int)reader.TokenStartIndex + 1;
            var (isEmpty, isThere) = (true, false);
            while (!isThere && reader.Read() && reader.TokenType == JsonTokenType.PropertyName)
            {
                isEmpty = false;
                isThere = reader.ValueTextEquals(path[level]);
                if (isThere) reader.Read();
                else reader.Skip();
            }
            var indent = new string(' ', 2 * (level + 1));
            if (!isThere)
                return Replace(inside, inside, $"{lineEnd}{indent}{JsonSerializer.Serialize(path[level])}: {Nested(level + 1)}{(isEmpty ? lineEnd + indent[2..] : ",")}");

            if (level < path.Count - 1 && reader.TokenType == JsonTokenType.StartObject) continue;
            var start = (int)reader.TokenStartIndex;
            reader.Skip();
            return Replace(start, (int)reader.BytesConsumed, Nested(level + 1));

            string Nested(int from) => string.Concat(path.Skip(from).Select(name => $"{{ {JsonSerializer.Serialize(name)}: "))
                + value.ReplaceLineEndings(lineEnd + indent) + string.Concat(Enumerable.Repeat(" }", path.Count - from));
        }

        string Replace(int start, int end, string with) =>
            Encoding.UTF8.GetString(bytes.AsSpan(0, start)) + with + Encoding.UTF8.GetString(bytes.AsSpan(end));
    }
}
