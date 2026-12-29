using System.Text.Json.Nodes;

internal static partial class NativeProcessAgent
{
    // Each line is a native ACP response. The scripted agent deliberately
    // ignores cwd so the service's exact directory check is observable.
    sealed class Discovery(string home)
    {
        readonly HashSet<string> finished = new(StringComparer.Ordinal);

        internal void List(JsonObject frame)
        {
            var finish = Path.Combine(home, "finish.txt");
            if (File.Exists(finish) && File.ReadAllText(finish) is { Length: > 0 } id && finished.Add(id))
            {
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
            void Error(int code) => Console.WriteLine(new JsonObject
            {
                ["jsonrpc"] = "2.0", ["id"] = frame["id"]!.DeepClone(),
                ["error"] = new JsonObject { ["code"] = code, ["message"] = "Scripted list failure." },
            }.ToJsonString());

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
                Replay(frame);
                Replay(pending);
                pending = null;
                return;
            }
            Replay(frame);
        }

        static void Emit(JsonNode row) => Console.WriteLine(new JsonObject
        {
            ["jsonrpc"] = "2.0", ["method"] = "session/update", ["params"] = row,
        }.ToJsonString());

        void Replay(JsonObject frame)
        {
            var root = (string)frame["params"]!["sessionId"]!;
            foreach (var line in File.ReadLines(Path.Combine(home, "histories.jsonl")))
            {
                var row = JsonNode.Parse(line)!;
                if ((string?)row["sessionId"] != root) continue;
                Emit(row);
            }
            Console.WriteLine(new JsonObject
            {
                ["jsonrpc"] = "2.0", ["id"] = frame["id"]!.DeepClone(), ["result"] = new JsonObject(),
            }.ToJsonString());
        }
    }
}
