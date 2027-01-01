using System.Diagnostics;
using System.Text.Json.Nodes;

internal static partial class NativeProcessAgent
{
    // A scripted MCP client, only for the two private new sessions. Never
    // execute a command supplied by ACP. The harness pins its own test binary.
    sealed class PeerScript(string home, string exe) : IDisposable
    {
        readonly string log = Path.Combine(home, "tools.txt");
        readonly JsonNode script = JsonNode.Parse(File.ReadAllText(Path.Combine(home, "pair.json")))!;
        Process? server;
        int serial;

        internal async Task StartAsync(JsonNode? list)
        {
            if (list is not JsonArray { Count: 1 } || list[0] is not JsonObject mcp || (string?)mcp["type"] != "stdio" ||
                (string?)mcp["command"] != exe || mcp["env"] is not JsonArray { Count: 0 } ||
                mcp["args"] is not JsonArray args || args.Select(x => (string?)x).ToArray() is not
                    ["peers", "--pipe", string pipe, "--token", string token] ||
                !pipe.StartsWith("gyn207-tools-", StringComparison.Ordinal) ||
                !Guid.TryParseExact(pipe["gyn207-tools-".Length..], "N", out _) || !Guid.TryParseExact(token, "N", out _))
                throw new InvalidDataException("Invalid isolated MCP declaration.");
            server = Process.Start(new ProcessStartInfo(exe, ["peers", "--pipe", pipe, "--token", token])
            {
                UseShellExecute = false, CreateNoWindow = true,
                RedirectStandardInput = true, RedirectStandardOutput = true,
            })!;
            await Request("initialize", JsonNode.Parse("""
                {"protocolVersion":"2025-11-25","capabilities":{},"clientInfo":{"name":"private-script","version":"1"}}
                """)!.AsObject());
            await server.StandardInput.WriteLineAsync("""{"jsonrpc":"2.0","method":"notifications/initialized"}""");
            var tools = (await Request("tools/list", []))["tools"]!.AsArray();
            foreach (var name in new[] { "send_message", "read_assignment", "update_assignment", "read_report" })
                if (!tools.Any(t => (string?)t?["name"] == name)) throw new InvalidDataException(name);
            await Call("send_message", Message(), deny: true); // before the creator can have its response
        }

        JsonObject Message() => new()
        {
            ["session_id"] = (string)script["target"]!, ["delivery"] = "queue", ["text"] = (string)script["body"]!,
        };

        internal async Task<string> AnswerAsync(string prompt)
        {
            var result = (string)script["answer"]!;
            if (prompt.StartsWith("[Delegation", StringComparison.Ordinal))
            {
                var id = After(prompt, "assignment_id ");
                var task = await Call("read_assignment", new JsonObject { ["assignment_id"] = id, ["source"] = "delegation" });
                if ((string?)task["delivery"] != "delivered" || (string?)task["status"] != "open" ||
                    !prompt.Contains((string)script["body"]!, StringComparison.Ordinal)) throw new InvalidDataException();
                var update = new JsonObject
                {
                    ["assignment_id"] = id, ["outcome"] = "completed", ["summary"] = "explicit child outcome",
                    ["expected_revision"] = (long)task["revision"]!, ["generation"] = (string)task["generation"]!,
                    ["operation_id"] = Guid.NewGuid().ToString("N"),
                };
                await Call("update_assignment", With(update, "generation", "wrong"), deny: true);
                await Call("update_assignment", With(update, "expected_revision", 5), deny: true);
                var ack = await Call("update_assignment", update);
                var retry = await Call("update_assignment", update);
                if (!JsonNode.DeepEquals(ack, retry) || (long?)ack["revision"] != 2) throw new InvalidDataException();
                await Call("update_assignment", With(update, "summary", "different"), deny: true);
                return result;
            }
            if (prompt.StartsWith("[Message", StringComparison.Ordinal))
            {
                var report = After(prompt, "read_report with report_id ");
                await Call("read_report", new JsonObject { ["report_id"] = "other" }, deny: true);
                var body = await Call("read_report", new JsonObject { ["report_id"] = report });
                if ((string?)body["text"] != result) throw new InvalidDataException("Expected full native answer.");
                return "checked " + result;
            }
            await Call("send_message", With(Message(), "session_id", "unrelated"), deny: true);
            await Call("send_message", With(Message(), "text", "foreign"), deny: true);
            var receipt = await Call("send_message", Message());
            if ((string?)receipt["status"] != "accepted") throw new InvalidDataException();
            await Call("send_message", Message(), deny: true); // new invocation, different request ID
            return "sent";
        }

        static string After(string text, string field) => text.Split(field, StringSplitOptions.None)[1].Split(' ')[0];

        static JsonObject With(JsonObject data, string key, JsonNode value)
        {
            var copy = data.DeepClone().AsObject();
            copy[key] = value;
            return copy;
        }

        async Task<JsonObject> Call(string tool, JsonObject args, bool deny = false)
        {
            var response = await Request("tools/call", new JsonObject { ["name"] = tool, ["arguments"] = args.DeepClone() });
            var failed = (bool?)response["isError"] == true;
            File.AppendAllLines(log, [(failed ? "-" : "+") + tool]);
            if (failed != deny) throw new InvalidDataException("Unexpected tool disposition for " + tool);
            return failed ? [] : JsonNode.Parse((string)response["content"]![0]!["text"]!)!.AsObject();
        }

        async Task<JsonObject> Request(string method, JsonObject body)
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            await server!.StandardInput.WriteLineAsync(new JsonObject
            {
                ["jsonrpc"] = "2.0", ["id"] = ++serial, ["method"] = method, ["params"] = body,
            }.ToJsonString());
            var line = await server.StandardOutput.ReadLineAsync(timeout.Token) ?? throw new EndOfStreamException();
            var reply = JsonNode.Parse(line)!;
            if ((int?)reply["id"] != serial || reply["result"] is not JsonObject data) throw new InvalidDataException(method);
            return data;
        }

        public void Dispose()
        {
            if (server is null) return;
            server.StandardInput.Close();
            if (!server.WaitForExit(5000)) server.Kill();
            server.Dispose();
        }
    }
}
