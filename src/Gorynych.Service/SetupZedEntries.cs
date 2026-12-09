using System.Text;
using System.Text.Json;

namespace Gorynych.Service;

/// <summary>Plans a minimal JSONC insertion without rewriting existing comments or values.</summary>
internal static class SetupZedEntries
{
    internal sealed record Plan(string Text, IReadOnlyList<string> Added, IReadOnlyList<string> Existing);
    static readonly JsonDocumentOptions Options = new() { AllowTrailingCommas = true, CommentHandling = JsonCommentHandling.Skip };

    internal static Plan Build(string text, IReadOnlyList<string> agents, string command)
    {
        // Utf8JsonReader offsets are bytes, so edit UTF-8 rather than UTF-16 indices.
        var bom = text.StartsWith('\uFEFF');
        if (bom) text = text[1..];
        var bytes = Encoding.UTF8.GetBytes(text);
        using var doc = JsonDocument.Parse(bytes, Options);
        if (doc.RootElement.ValueKind != JsonValueKind.Object) throw new JsonException("Zed settings must be an object.");
        var roots = doc.RootElement.EnumerateObject().Where(p => p.NameEquals("agent_servers")).ToArray();
        if (roots.Length > 1) throw new JsonException("Multiple agent_servers properties are ambiguous.");
        if (roots.Length == 1 && roots[0].Value.ValueKind != JsonValueKind.Object) throw new JsonException("agent_servers must be an object.");
        var existing = roots.Length == 0 ? new HashSet<string>(StringComparer.Ordinal) :
            roots[0].Value.EnumerateObject().Select(p => p.Name).ToHashSet(StringComparer.Ordinal);
        static string Name(string agent) => agent switch
        {
            "claude-acp" => "Gorynych: Claude ACP", "codex-acp" => "Gorynych: Codex ACP",
            "kimi" => "Gorynych: Kimi", "dsh" => "Gorynych: DeepSeek Harness", "omp" => "Gorynych: Oh My Pi",
            _ => throw new ArgumentException("Unknown agent: " + agent),
        };
        var already = agents.Where(a => existing.Contains(Name(a))).Select(Name).ToArray();
        var wanted = agents.Where(a => !existing.Contains(Name(a))).ToArray();
        if (wanted.Length == 0) return new((bom ? "\uFEFF" : "") + text, [], already);

        var reader = new Utf8JsonReader(bytes, new JsonReaderOptions { AllowTrailingCommas = true, CommentHandling = JsonCommentHandling.Skip });
        var targetDepth = roots.Length == 0 ? 0 : 1;
        var inTarget = targetDepth == 0;
        var nextTarget = false;
        var end = -1; var lastEnd = -1; var hasProperty = false;
        while (reader.Read())
        {
            if (!inTarget && reader.TokenType == JsonTokenType.PropertyName && reader.CurrentDepth == 1 && reader.ValueTextEquals("agent_servers")) nextTarget = true;
            else if (!inTarget && nextTarget && reader.TokenType == JsonTokenType.StartObject) { inTarget = true; nextTarget = false; }
            else if (inTarget && reader.TokenType == JsonTokenType.EndObject && reader.CurrentDepth == targetDepth)
            { end = checked((int)reader.TokenStartIndex); break; }
            else if (inTarget && reader.CurrentDepth == targetDepth + 1)
            {
                if (reader.TokenType == JsonTokenType.PropertyName) hasProperty = true;
                else if (reader.TokenType is JsonTokenType.String or JsonTokenType.Number or JsonTokenType.True or JsonTokenType.False or JsonTokenType.Null or JsonTokenType.EndObject or JsonTokenType.EndArray)
                    lastEnd = checked((int)reader.BytesConsumed);
            }
        }
        if (end < 0 || hasProperty && lastEnd < 0) throw new JsonException("Cannot locate insertion point.");
        var newline = text.Contains("\r\n", StringComparison.Ordinal) ? "\r\n" : "\n";
        var beforeClose = Encoding.UTF8.GetString(bytes, 0, end);
        var line = beforeClose.LastIndexOf('\n');
        var closingIndent = new string(beforeClose[(line + 1)..].TakeWhile(c => c is ' ' or '\t').ToArray());
        var indent = closingIndent + "  ";
        string Quote(string s) => "\"" + JsonEncodedText.Encode(s).ToString() + "\"";
        string Item(string a, string i) => i + Quote(Name(a)) + ": {" + newline +
            i + "  \"command\": " + Quote(command) + "," + newline +
            i + "  \"args\": [\"acp\", \"--agent\", " + Quote(a) + "]," + newline +
            i + "  \"auto_import_sessions\": true" + newline + i + "}";
        var insertion = roots.Length == 0
            ? indent + "\"agent_servers\": {" + newline + string.Join("," + newline, wanted.Select(a => Item(a, indent + "  "))) + newline + indent + "}"
            : string.Join("," + newline, wanted.Select(a => Item(a, indent)));
        // The text between the final value and closing brace contains only trivia and an optional comma.
        var comma = hasProperty && !HasComma(bytes.AsSpan(lastEnd, end - lastEnd));
        var closeOnOwnLine = line >= 0 && beforeClose[(line + 1)..].All(c => c is ' ' or '\t');
        var insertionPoint = closeOnOwnLine ? Encoding.UTF8.GetByteCount(beforeClose.AsSpan(0, line + 1)) : end;
        var output = Encoding.UTF8.GetString(bytes, 0, insertionPoint) + (closeOnOwnLine ? "" : newline) + insertion + newline +
            (closeOnOwnLine ? "" : closingIndent) + Encoding.UTF8.GetString(bytes, insertionPoint, bytes.Length - insertionPoint);
        if (comma)
        {
            var prefix = Encoding.UTF8.GetString(bytes, 0, lastEnd);
            output = prefix + "," + output[prefix.Length..];
        }
        if (bom) output = "\uFEFF" + output;
        using var verified = JsonDocument.Parse(output.TrimStart('\uFEFF'), Options);
        return new(output, wanted.Select(Name).ToArray(), already);
    }

    static bool HasComma(ReadOnlySpan<byte> trivia)
    {
        for (var i = 0; i < trivia.Length; i++)
        {
            if (trivia[i] == (byte)',') return true;
            if (trivia[i] != (byte)'/' || i + 1 >= trivia.Length) continue;
            if (trivia[i + 1] == (byte)'/') { i += 2; while (i < trivia.Length && trivia[i] != (byte)'\n') i++; }
            else if (trivia[i + 1] == (byte)'*') { i += 2; while (i + 1 < trivia.Length && !(trivia[i] == (byte)'*' && trivia[i + 1] == (byte)'/')) i++; i++; }
        }
        return false;
    }
}
