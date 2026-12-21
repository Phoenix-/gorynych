using System.Globalization;
using System.Text;
using System.Text.Json.Nodes;
using Gorynych.Acp;
using Gorynych.Acp.JsonRpc;

namespace Gorynych.Service;

/// <summary>Pages the combined local and cached remote directory for both MCP faces.</summary>
internal static class PeerListing
{
    const int PageSize = 30;

    internal static JsonObject Page(JsonObject listing, string? query, string? cursor, bool includeArchived)
    {
        query ??= "";
        var rows = listing["sessions"]!.AsArray().OfType<JsonObject>().Select(r => (JsonObject)r.DeepClone()).ToList();
        var machines = listing["remoteMachines"] as JsonArray ?? [];
        foreach (var machine in machines.OfType<JsonObject>())
        {
            foreach (var original in (machine["sessions"] as JsonArray ?? []).OfType<JsonObject>())
            {
                var row = (JsonObject)original.DeepClone();
                row["machine"] = (string?)machine["machine"];
                if (row["parent"] is { } parent) { row["parent_session_id"] = parent.DeepClone(); row.Remove("parent"); }
                rows.Add(row);
            }
            machine.Remove("sessions");
        }
        static string Id(JsonObject r) => (string?)r["session_id"] ?? "";
        static string Machine(JsonObject r) => (string?)r["machine"] ?? "";
        static long Time(JsonObject r) => DateTimeOffset.TryParse((string?)r["updated_at"], CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var t) ? t.UtcTicks : 0;
        var sorted = rows.Where(r => query.Length == 0 || ((string?)r["title"] ?? "").Contains(query, StringComparison.OrdinalIgnoreCase) || Id(r).StartsWith(query, StringComparison.OrdinalIgnoreCase))
            .OrderByDescending(Time).ThenBy(Machine, StringComparer.Ordinal).ThenBy(Id, StringComparer.Ordinal).ToList();
        JsonObject? key = null;
        if (cursor is not null)
        {
            try
            {
                var encoded = cursor.Replace('-', '+').Replace('_', '/');
                encoded = encoded.PadRight((encoded.Length + 3) / 4 * 4, '=');
                key = JsonNode.Parse(Encoding.UTF8.GetString(Convert.FromBase64String(encoded))) as JsonObject;
                if ((int?)key?["v"] != 1 || (string?)key?["q"] != query || (bool?)key?["a"] != includeArchived ||
                    key?["t"] is not JsonValue tv || !tv.TryGetValue<long>(out _) || (string?)key?["m"] is null || (string?)key?["i"] is null) throw new FormatException();
            }
            catch (Exception e) when (e is FormatException or System.Text.Json.JsonException or InvalidOperationException)
            { throw new JsonRpcException(JsonRpcException.InvalidParams, "Invalid cursor or changed query or include_archived"); }
        }
        if (key is not null)
        {
            var time = (long)key["t"]!; var machine = (string)key["m"]!; var id = (string)key["i"]!;
            sorted = sorted.Where(r => Time(r) < time || Time(r) == time && (StringComparer.Ordinal.Compare(Machine(r), machine) > 0 || Machine(r) == machine && StringComparer.Ordinal.Compare(Id(r), id) > 0)).ToList();
        }
        var page = sorted.Take(PageSize).ToList();
        listing["sessions"] = new JsonArray(page.Select(r => (JsonNode)r).ToArray());
        listing["paged"] = true;
        listing["filtered"] = query.Length > 0;
        listing["remaining"] = sorted.Count - page.Count;
        if (sorted.Count > page.Count)
        {
            var last = page[^1];
            var token = new JsonObject { ["v"] = 1, ["q"] = query, ["a"] = includeArchived, ["t"] = Time(last), ["m"] = Machine(last), ["i"] = Id(last) };
            listing["nextCursor"] = Convert.ToBase64String(Encoding.UTF8.GetBytes(token.ToJsonString(AcpJson.TextOptions))).TrimEnd('=').Replace('+', '-').Replace('/', '_');
        }
        return listing;
    }
}
