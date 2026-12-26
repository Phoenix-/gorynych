using System.Text.Json.Nodes;
using Gorynych.Service.Hosts;

namespace Gorynych.Service;

public sealed partial class AgentHost
{
    internal sealed partial class NativeWriter
    {
        // A bounded observation, never a recovery cursor. Re-read the retained
        // overlap on each sample so a lost response needs no local acknowledgement.
        internal sealed record Observation(SessionFeed.HistoricalDialogue Previous,
            NativeIngress.Cursor Marker, NativeIngress.Cursor Next, Guid Attachment,
            NativeRangeProof Prefix, IReadOnlyList<NativeSessionUpdate> Delta, JsonObject CurrentState)
        {
            // A sparse advance can change the end without adding a single row.
            // Only a full observation omits both predecessor fields.
            internal NativeIngress.Cursor? PreviousEnd { get; init; }
            internal NativeRangeProof? PreviousPrefix { get; init; }
        }

        internal async Task<Observation?> ObserveReplacementAsync(Observation? prior, CancellationToken ct)
        {
            bool Attached() => Current() && host.RouteOf(scope.Root) == link &&
                store.ReadRoute(scope) is { } route && route.Token == token &&
                route.Connection == link.NativeConnectionId;

            ct.ThrowIfCancellationRequested();
            // Read the predecessor and the successor's binding in one snapshot.
            // The host round trip outlives that snapshot, so recheck Attached below.
            if (!Current() || link.NativeConnectionId is not Guid connection ||
                SessionFeed.ReadReplacementDialogue(scope, store, token, connection) is not { } old ||
                UpdateMetadata.Text(old.RootState["state"]) != "idle" ||
                old.RootState["background"] is not JsonArray { Count: 0 } ||
                await NativeHostRead.SampleAsync(host, link, scope.Root, ct) is not { } sample ||
                !Matches(old, sample.Replay)) return null;

            var marker = sample.Replay.End;
            var skip = 0;
            if (prior != null)
            {
                skip = prior.Prefix.Count;
                if (prior.Attachment != token || marker != prior.Marker ||
                    prior.Previous.Checkpoint != old.Checkpoint || prior.Previous.Digest != old.Digest ||
                    prior.Next.Position > sample.Next.Position ||
                    skip > sample.Tail.Count || prior.Prefix != NativeRangeProof.Create(marker.Position,
                        prior.Next, sample.Tail.Take(skip).ToArray())) return null;
            }

            var reserved = old.History.Select(x => UpdateMetadata.Text(x.Patch["messageId"])).ToHashSet();
            reserved.UnionWith(old.Inputs.Select(x => x.NativeId));
            JsonObject? state = null;
            foreach (var row in sample.Tail)
            {
                var patch = row.Update;
                if (UpdateMetadata.Text(patch["sessionUpdate"]) == "state_update")
                {
                    if (UpdateMetadata.Text(patch["state"]) is not ("idle" or "running") ||
                        patch["background"] is not JsonArray { Count: 0 }) return null;
                    state = patch;
                }
                else if (UpdateMetadata.Text(patch["sessionUpdate"]) != "agent_message_chunk" ||
                    UpdateMetadata.Text(patch["messageId"]) is not { Length: > 0 } id || reserved.Contains(id) ||
                    !TextBlock(patch["content"])) return null;
            }
            ct.ThrowIfCancellationRequested();
            if (state == null || !Attached()) return null;
            return new(old, marker, sample.Next, token,
                NativeRangeProof.Create(marker.Position, sample.Next, sample.Tail),
                sample.Tail.Skip(skip).ToArray(), state)
            {
                PreviousEnd = prior?.Next,
                PreviousPrefix = prior?.Prefix,
            };
        }

        static bool TextBlock(JsonNode? block) => block is JsonObject obj &&
            UpdateMetadata.Text(obj["type"]) == "text" && UpdateMetadata.Text(obj["text"]) != null;

        // Only contiguous text messages. Keep every block boundary, including
        // empty blocks. The service ID survives in Previous, never in the comparison.
        static bool Matches(SessionFeed.HistoricalDialogue old, NativeIngress.ReplaySlice replay)
        {
            if (old.History.Any(x => x.Target != replay.End.Root)) return false;
            var bindings = new Dictionary<string, string>();
            foreach (var input in old.Inputs)
                if (input.NativeId is not { Length: > 0 } native || !bindings.TryAdd(input.Id, native)) return false;

            static JsonArray? Messages(IEnumerable<JsonObject?> stream, Dictionary<string, string>? map)
            {
                var seen = new HashSet<string>();
                var result = new JsonArray();
                JsonArray? blocks = null;
                string? current = null, role = null;
                foreach (var patch in stream)
                {
                    if (patch == null || UpdateMetadata.Text(patch["messageId"]) is not { Length: > 0 } id ||
                        UpdateMetadata.Text(patch["sessionUpdate"]) is not { } kind) return null;
                    if (map != null && kind is ("user_message" or "user_message_chunk"))
                    {
                        if (!map.TryGetValue(id, out var native)) return null;
                        id = native;
                    }
                    if (kind is "user_message" or "agent_message")
                    {
                        if (blocks?.Count == 0 || !seen.Add(id) || patch["content"] is not JsonArray content ||
                            !content.All(TextBlock)) return null;
                        current = id;
                        role = kind;
                        var message = patch.DeepClone().AsObject();
                        message["messageId"] = id;
                        blocks = message["content"]!.AsArray();
                        result.Add((JsonNode)message);
                    }
                    else
                    {
                        if (blocks == null || id != current || kind != role + "_chunk" ||
                            !TextBlock(patch["content"]) || patch.Count != 3) return null;
                        blocks.Add(patch["content"]!.DeepClone());
                    }
                }
                return blocks is { Count: > 0 } ? result : null;
            }

            return Messages(old.History.Select(x => x.Patch), bindings) is { } expected &&
                JsonNode.DeepEquals(expected, Messages(replay.History.Select(
                    row => V2ClientProjection.Update(row, history: true)), null));
        }
    }
}
