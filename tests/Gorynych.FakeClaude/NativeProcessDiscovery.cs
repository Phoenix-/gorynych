using System.Text.Json.Nodes;

internal static partial class NativeProcessAgent
{
    // A null item marks the response, which may precede the last state.
    // Read frozen recordings in place, without duplicating a user's text.
    static IEnumerable<JsonObject?> RecordedFrames(string directory, string recording, string root)
    {
        bool addressed = Path.GetFileName(recording) is "wire-1.jsonl" or "wire-2.jsonl";
        var control = Path.Combine(directory, "empty-children.txt");
        foreach (var saved in File.ReadLines(recording))
        {
            var row = JsonNode.Parse(saved)!.AsObject();
            if (!addressed)
            {
                if ((string?)row["sessionUpdate"] == "replay_complete" && File.Exists(control))
                    foreach (var child in File.ReadLines(control))
                        yield return new JsonObject
                        {
                            ["sessionId"] = child, ["update"] = new JsonObject { ["sessionUpdate"] = "replay_complete" },
                        };
                yield return new JsonObject { ["sessionId"] = root, ["update"] = row };
            }
            else if (row.ContainsKey("reply")) yield return null;
            else yield return new JsonObject { ["sessionId"] = (string)row["sessionId"]!, ["update"] = row["update"]!.DeepClone() };
        }
        if (!addressed) yield return null;
    }

    // Each line is a native ACP response. The scripted agent deliberately
    // ignores cwd so the service's exact directory check is observable.
    sealed class Discovery(string home, string primary, string? recording)
    {
        // Release each simulated terminal out of band. A busy adapter can
        // reject all list calls during service restart.
        async Task FinishAsync(string id)
        {
            var signal = Path.Combine(home, id == primary ? "release-first" : "release-second");
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(90));
            while (!File.Exists(signal)) await Task.Delay(20, timeout.Token);
            Emit(new JsonObject
            {
                ["sessionId"] = id,
                ["update"] = JsonNode.Parse("""{"sessionUpdate":"terminal_update","terminalId":"shell","exitStatus":{"exitCode":0}}"""),
            });
            Emit(new JsonObject
            {
                ["sessionId"] = id,
                ["update"] = JsonNode.Parse("""{"sessionUpdate":"state_update","state":"idle","background":[]}"""),
            });
        }

        internal void List(JsonObject frame)
        {
            void Error(int code) => Console.WriteLine(new JsonObject
            {
                ["jsonrpc"] = "2.0", ["id"] = frame["id"]!.DeepClone(),
                ["error"] = new JsonObject { ["code"] = code, ["message"] = "Scripted list failure." },
            }.ToJsonString());

            if (File.Exists(Path.Combine(home, "no-list"))) { Error(-32603); return; }
            string? cursor = (string?)frame["params"]?["cursor"];
            string? expected = null;
            foreach (var line in File.ReadLines(Path.Combine(home, "pages.jsonl")))
            {
                var page = JsonNode.Parse(line)!;
                if (expected == cursor)
                {
                    var failure = Path.Combine(home, "fail-page");
                    if (File.Exists(failure) && cursor == File.ReadAllText(failure)) { Error(-32603); return; }
                    Console.WriteLine(new JsonObject
                    {
                        ["jsonrpc"] = "2.0", ["id"] = frame["id"]!.DeepClone(), ["result"] = page,
                    }.ToJsonString());
                    return;
                }
                expected = (string?)page["nextCursor"];
                if (expected is null) break;
            }
            Error(-32602);
        }

        JsonObject? pending;
        bool overlapped;

        internal void Resume(JsonObject frame)
        {
            if (!overlapped && File.Exists(Path.Combine(home, "overlap")))
            {
                if (pending is null) { pending = frame; return; }
                // Both requests must have crossed the real host connection
                // before either answer is allowed through.
                overlapped = true;
                using var first = Frames(frame).GetEnumerator();
                using var second = Frames(pending).GetEnumerator();
                while (true)
                {
                    bool a = first.MoveNext(), b = second.MoveNext();
                    if (!a && !b) break;
                    if (a) Write(frame, first.Current);
                    if (b) Write(pending, second.Current);
                }
                pending = null;
                return;
            }
            foreach (var item in Frames(frame)) Write(frame, item);
        }

        static void Emit(JsonNode row) => Console.WriteLine(new JsonObject
        {
            ["jsonrpc"] = "2.0", ["method"] = "session/update", ["params"] = row,
        }.ToJsonString());

        IEnumerable<JsonObject?> Frames(JsonObject frame)
        {
            var root = (string)frame["params"]!["sessionId"]!;
            if (!string.IsNullOrEmpty(recording))
            {
                var path = root == primary ? recording : Environment.GetEnvironmentVariable("GORYNYCH_TEST_NATIVE_TREE_RECORDING")!;
                foreach (var item in RecordedFrames(home, path, root)) yield return item;
                yield break;
            }
            foreach (var line in File.ReadLines(Path.Combine(home, "histories.jsonl")))
            {
                var row = JsonNode.Parse(line)!.AsObject();
                var owner = (string?)row["root"] ?? (string?)row["sessionId"];
                if (owner != root) continue;
                row.Remove("root");
                if (row["update"]?["background"] is JsonArray { Count: > 0 }) _ = FinishAsync(root);
                yield return row;
            }
            yield return null;
        }

        static void Write(JsonObject frame, JsonObject? item)
        {
            if (item is not null) Emit(item);
            else Console.WriteLine(new JsonObject
            {
                ["jsonrpc"] = "2.0", ["id"] = frame["id"]!.DeepClone(), ["result"] = new JsonObject(),
            }.ToJsonString());
        }
    }
}
