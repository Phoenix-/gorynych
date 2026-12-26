using System.Text;
using System.Text.Json.Nodes;

namespace Gorynych.Service;

internal sealed partial class SessionFeed
{
    // Only the opted-in, continuous publication experiment can retain inputs.
    // State snapshots collapse in a cut, so index by ordered entities only.
    internal sealed record PublishedInput(int After, string Id, string[] Blocks, bool Steer, string? NativeId = null);
    volatile PublishedInput[] nativeInputs = [];
    int nativeEntities, nativeInputBytes;

    internal async Task ObserveNativeInputAsync(NativePublication? barrier, object? route, JsonObject? binding)
    {
        await gate.WaitAsync();
        try
        {
            if (Retired) return;
            if (binding is null)
            {
                Published(barrier);
                return;
            }
            // The one-turn handoff has no continuous publication chain.
            // Retain its exact host binding only until this subscriber joins.
            lock (clientsGate)
                foreach (var (client, tail) in replayTails)
                {
                    if (client.DiagnosticWriter == null) continue;
                    if (route == null || tail.Binding != null ||
                        !Guid.TryParseExact(UpdateMetadata.Text(binding["connection"]), "D", out var connection) ||
                        UpdateMetadata.Text(binding["serviceId"]) is not { Length: > 0 and <= 256 } service ||
                        UpdateMetadata.Text(binding["nativeId"]) is not { Length: > 0 and <= 256 } source)
                        tail.Overflowed = true;
                    else tail.Binding = (connection, service, source);
                }
            if (nativeFrontier is null) return;
            var index = Array.FindIndex(nativeInputs, x => !x.Steer && x.Id == UpdateMetadata.Text(binding["serviceId"]));
            if (!ReferenceEquals(route, nativeFrontier.Route) || index < 0 ||
                UpdateMetadata.Text(binding["nativeId"]) is not { Length: > 0 and <= 256 } native ||
                nativeInputs[index].NativeId is not null || nativeInputs.Any(x => x.NativeId == native))
            {
                BreakPublication();
                return;
            }
            var next = nativeInputs.ToArray();
            next[index] = next[index] with { NativeId = native };
            nativeInputs = next;
        }
        finally { gate.Release(); }
    }

    bool RememberNativeInput(IReadOnlyList<JsonNode> model, bool steer)
    {
        if (nativeFrontier is null || model.Count is 0 or > 256 || nativeInputs.Length >= 128)
            return false;
        string? id = null;
        var blocks = new string[model.Count];
        for (var i = 0; i < model.Count; i++)
        {
            if (model[i] is not JsonObject row ||
                V2ClientProjection.Update(row, history: true) is not { } patch ||
                UpdateMetadata.Text(patch["sessionUpdate"]) != "user_message_chunk" ||
                patch["content"] is not JsonObject content || UpdateMetadata.Text(content["type"]) != "text" ||
                UpdateMetadata.Text(content["text"]) is null ||
                UpdateMetadata.Text(patch["messageId"]) is not { Length: > 0 } key ||
                (id ??= key) != key) return false;
            blocks[i] = patch.ToJsonString();
            var size = Encoding.UTF8.GetByteCount(blocks[i]);
            if (size > 1048576 - nativeInputBytes) return false;
            nativeInputBytes += size;
        }
        if (nativeInputs.Any(input => input.Id == id)) return false;
        nativeInputs = [.. nativeInputs, new PublishedInput(nativeEntities, id!, blocks, steer)];
        return true;
    }
}
