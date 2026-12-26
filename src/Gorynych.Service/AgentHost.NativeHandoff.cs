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

            var reserved = old.History.Select(x => (x.Target, UpdateMetadata.Text(x.Patch["messageId"]))).ToHashSet();
            reserved.UnionWith(old.Inputs.Select(x => (scope.Root, x.NativeId)));
            var state = NativeIngress.ReplacementState(sample.Replay, sample.Tail, reserved);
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

        // Compare work patches in order. Only fold contiguous message chunks, keeping
        // every block boundary. Service IDs survive in Previous.
        static bool Matches(SessionFeed.HistoricalDialogue old, NativeIngress.ReplaySlice replay)
        {
            var bindings = new Dictionary<string, string>();
            foreach (var input in old.Inputs)
                if (input.NativeId is not { Length: > 0 } native || !bindings.TryAdd(input.Id, native)) return false;

            static JsonArray? Transcript(IEnumerable<JsonObject?> stream, Dictionary<string, string>? map)
            {
                var seen = new HashSet<string>();
                var result = new JsonArray();
                JsonArray? blocks = null;
                string? current = null, role = null;
                foreach (var patch in stream)
                {
                    if (patch == null || UpdateMetadata.Text(patch["sessionUpdate"]) is not { } kind) return null;
                    if (kind is "subagent_update" or "tool_call_update" or "tool_call_content_chunk" or
                        "terminal_update" or "terminal_output_chunk")
                    {
                        if (blocks?.Count == 0) return null;
                        blocks = null;
                        result.Add(patch.DeepClone());
                        continue;
                    }
                    if (UpdateMetadata.Text(patch["messageId"]) is not { Length: > 0 } id) return null;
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
                        // Codex can add null envelope metadata on replay. Compare
                        // only initial message headers this way, never update patches,
                        // content blocks or stored/wire JSON.
                        if (message["_meta"] == null) message.Remove("_meta");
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
                return blocks?.Count == 0 || result.Count == 0 ? null : result;
            }

            // The producer can interleave child replays differently. Ordering,
            // message identity and service-to-native bindings are per session.
            var incoming = replay.History.ToLookup(x => x.SessionId);
            var saved = old.History.ToLookup(x => x.Target);
            if (incoming.Count != saved.Count) return false;
            foreach (var route in saved)
            {
                var map = route.Key == replay.End.Root ? bindings : null;
                if (Transcript(route.Select(x => x.Patch), map) is not { } expected ||
                    !JsonNode.DeepEquals(expected, Transcript(incoming[route.Key].Select(
                        row => V2ClientProjection.Update(row, history: true)), null))) return false;
            }
            return true;
        }
    }
}
