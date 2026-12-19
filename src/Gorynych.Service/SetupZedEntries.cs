using System.Text;
using System.Text.Json;

namespace Gorynych.Service;

/// <summary>Plans a minimal JSONC insertion without rewriting existing comments or values.</summary>
internal static class SetupZedEntries
{
    internal sealed record Plan(string Text, IReadOnlyList<string> Added, IReadOnlyList<string> Existing,
        IReadOnlyList<string> Fixed, bool AcpBetaAdded, string? AcpBetaProblem);
    static readonly JsonDocumentOptions Options = new() { AllowTrailingCommas = true, CommentHandling = JsonCommentHandling.Skip };

    internal static Plan Build(string text, IReadOnlyList<string> agents, string command, bool enableAcpBeta = false)
    {
        // Utf8JsonReader offsets are bytes, so edit UTF-8 rather than UTF-16 indices.
        var bom = text.StartsWith('\uFEFF');
        if (bom) text = text[1..];
        var bytes = Encoding.UTF8.GetBytes(text);
        using var doc = JsonDocument.Parse(bytes, Options);
        if (doc.RootElement.ValueKind != JsonValueKind.Object) throw new JsonException("Zed settings must be an object.");
        var acpBeta = enableAcpBeta ? DoctorClients.ReadAcpBeta(doc.RootElement) : default;
        var addAcpBeta = enableAcpBeta && acpBeta.Value is null && acpBeta.Problem is null;
        var roots = agents.Count == 0 ? [] :
            doc.RootElement.EnumerateObject().Where(p => p.NameEquals("agent_servers")).ToArray();
        if (roots.Length > 1) throw new JsonException("Multiple agent_servers properties are ambiguous.");
        if (roots.Length == 1 && roots[0].Value.ValueKind != JsonValueKind.Object) throw new JsonException("agent_servers must be an object.");
        static string Name(string agent) => agent switch
        {
            "claude-acp" => "Gorynych: Claude ACP", "codex-acp" => "Gorynych: Codex ACP",
            "kimi" => "Gorynych: Kimi", "dsh" => "Gorynych: DeepSeek Harness", "omp" => "Gorynych: Oh My Pi",
            _ => throw new ArgumentException("Unknown agent: " + agent),
        };
        var existing = roots.Length == 0 ? new HashSet<string>(StringComparer.Ordinal) :
            roots[0].Value.EnumerateObject().Select(p => p.Name).ToHashSet(StringComparer.Ordinal);
        var needsFix = new HashSet<string>(StringComparer.Ordinal);
        if (roots.Length != 0)
            foreach (var name in agents.Select(Name).Where(existing.Contains))
            {
                var matching = roots[0].Value.EnumerateObject().Where(p => p.Name == name).ToArray();
                if (matching.Length != 1 || matching[0].Value.ValueKind != JsonValueKind.Object)
                    throw new JsonException($"Cannot safely repair {name}: entry is not a unique object.");
                var types = matching[0].Value.EnumerateObject().Where(p => p.NameEquals("type")).ToArray();
                if (types.Length > 1) throw new JsonException($"Cannot safely repair {name}: multiple type fields.");
                if (types.Length == 0 || types[0].Value.ValueKind != JsonValueKind.String || types[0].Value.GetString() != "custom") needsFix.Add(name);
            }
        var fixedNames = agents.Select(Name).Where(needsFix.Contains).ToArray();
        if (fixedNames.Length != 0) text = RepairTypes(bytes, needsFix);
        var already = agents.Where(a => existing.Contains(Name(a)) && !needsFix.Contains(Name(a))).Select(Name).ToArray();
        var wanted = agents.Where(a => !existing.Contains(Name(a))).ToArray();
        if (wanted.Length != 0)
        {
            text = InsertProperties(text, roots.Length == 0 ? null : "agent_servers", (indent, newline) =>
            {
                string Item(string a, string i) => i + Quote(Name(a)) + ": {" + newline + i + "  \"type\": \"custom\"," + newline +
                    i + "  \"command\": " + Quote(command) + "," + newline +
                    i + "  \"args\": [\"acp\", \"--agent\", " + Quote(a) + "]," + newline +
                    i + "  \"auto_import_sessions\": true" + newline + i + "}";
                return roots.Length == 0
                    ? indent + "\"agent_servers\": {" + newline + string.Join("," + newline, wanted.Select(a => Item(a, indent + "  "))) + newline + indent + "}"
                    : string.Join("," + newline, wanted.Select(a => Item(a, indent)));
            });
        }
        if (addAcpBeta)
        {
            const string flag = "\"acp-beta\": \"on\"";
            text = InsertProperties(text, acpBeta.HasFeatureFlags ? "feature_flags" : null, (indent, newline) =>
                acpBeta.HasFeatureFlags ? indent + flag : indent + "\"feature_flags\": {" + newline + indent + "  " + flag + newline + indent + "}");
        }
        using var verified = JsonDocument.Parse(text, Options);
        return new((bom ? "\uFEFF" : "") + text, wanted.Select(Name).ToArray(), already, fixedNames, addAcpBeta, acpBeta.Problem);
    }

    static string Quote(string s) => "\"" + JsonEncodedText.Encode(s).ToString() + "\"";
    static string InsertProperties(string text, string? objectProperty, Func<string, string, string> format)
    {
        var bytes = Encoding.UTF8.GetBytes(text);

        var reader = new Utf8JsonReader(bytes, new JsonReaderOptions { AllowTrailingCommas = true, CommentHandling = JsonCommentHandling.Skip });
        var targetDepth = objectProperty is null ? 0 : 1;
        var inTarget = targetDepth == 0;
        var nextTarget = false;
        var end = -1; var lastEnd = -1; var hasProperty = false;
        while (reader.Read())
        {
            if (!inTarget && reader.TokenType == JsonTokenType.PropertyName && reader.CurrentDepth == 1 && reader.ValueTextEquals(objectProperty)) nextTarget = true;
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
        var insertion = format(closingIndent + "  ", newline);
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
        return output;
    }

    static string RepairTypes(byte[] bytes, HashSet<string> names)
    {
        var edits = new List<(int Start, int End, string Replacement)>();
        var reader = new Utf8JsonReader(bytes, new JsonReaderOptions { AllowTrailingCommas = true, CommentHandling = JsonCommentHandling.Skip });
        var servers = false; var nextServers = false; string? entry = null; var type = false; var hasType = false; var start = 0; var hasOther = false;
        while (reader.Read())
        {
            if (!servers && reader.TokenType == JsonTokenType.PropertyName && reader.CurrentDepth == 1 && reader.ValueTextEquals("agent_servers")) nextServers = true;
            else if (!servers && nextServers && reader.TokenType == JsonTokenType.StartObject) { servers = true; nextServers = false; }
            else if (servers && reader.TokenType == JsonTokenType.EndObject && reader.CurrentDepth == 1) break;
            else if (servers && reader.TokenType == JsonTokenType.PropertyName && reader.CurrentDepth == 2)
                entry = names.Contains(reader.GetString()!) ? reader.GetString() : null;
            else if (entry is not null && reader.TokenType == JsonTokenType.StartObject && reader.CurrentDepth == 2)
            { start = checked((int)reader.BytesConsumed); hasType = false; hasOther = false; }
            else if (entry is not null && reader.TokenType == JsonTokenType.PropertyName && reader.CurrentDepth == 3)
            { type = reader.ValueTextEquals("type"); hasType |= type; hasOther = true; }
            else if (entry is not null && type && reader.CurrentDepth == 3)
            {
                var from = checked((int)reader.TokenStartIndex);
                if (reader.TokenType is JsonTokenType.StartObject or JsonTokenType.StartArray) reader.Skip();
                edits.Add((from, checked((int)reader.BytesConsumed), "\"custom\"")); type = false;
            }
            else if (entry is not null && reader.TokenType == JsonTokenType.EndObject && reader.CurrentDepth == 2)
            { if (!hasType) edits.Add((start, start, "\"type\": \"custom\"" + (hasOther ? "," : ""))); entry = null; }
        }
        var result = Encoding.UTF8.GetString(bytes);
        foreach (var e in edits.OrderByDescending(e => e.Start))
        {
            var startChar = Encoding.UTF8.GetCharCount(bytes.AsSpan(0, e.Start));
            var endChar = Encoding.UTF8.GetCharCount(bytes.AsSpan(0, e.End));
            result = result[..startChar] + e.Replacement + result[endChar..];
        }
        if (edits.Count != names.Count) throw new JsonException("Could not locate all entry types for repair.");
        return result;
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
