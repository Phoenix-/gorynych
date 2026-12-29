using System.Text.Json.Nodes;
using Gorynych.Acp.Hosting;

namespace Gorynych.Tests;

public sealed partial class ClientV2FaceTests
{
    // Match the request shape of the editor. It consumes the native echo
    // and does not request the private ID on the JSON-RPC response.
    [TestMethod, DoNotParallelize]
    [DataRow("codex-acp", "GORYNYCH_CODEX_DIALOGUE_ENTRY")]
    [DataRow("claude-acp", "GORYNYCH_CLAUDE_PROCESSING_ENTRY")]
    public async Task NativeProcessPilotUserCorrectionLive(string name, string variable)
    {
        if (Environment.GetEnvironmentVariable("GORYNYCH_LIVE") != "1" ||
            Environment.GetEnvironmentVariable("GORYNYCH_LIVE_STEERING_USER") != name ||
            Environment.GetEnvironmentVariable(variable) is not { Length: > 0 } entry)
        {
            Assert.Inconclusive($"Requires GORYNYCH_LIVE=1, GORYNYCH_LIVE_STEERING_USER={name} and {variable}.");
            return;
        }
        using var limit = new CancellationTokenSource(TimeSpan.FromMinutes(3));
        var ct = limit.Token;
        var home = TestDirs.New();
        entry = Path.GetFullPath(entry);
        var code = "EDIT" + Guid.NewGuid().ToString("N")[..10];
        const string prompt = "Isolated chat test. Without tools or files, write a numbered list of twenty short " +
            "phrases about mountains. If you receive a correction, skip the rest and follow the correction immediately.";
        var correction = $"Correction. Stop the list. Reply with exactly {code} now. No tools.";
        Console.WriteLine($"STEER user={name} home={home}");
        await using var lab = new ProcessLab(name, home, "", NativeProcessTrace(home, entry, ""));
        await lab.StartAsync(PilotMode, ct);
        string root, first, input;
        await using (var user = await lab.ClientAsync(PilotMode, true, ct))
        await using (var observer = await lab.ClientAsync(PilotMode, false, ct, requests: false))
        {
            var create = new JsonObject { ["cwd"] = lab.Workspace, ["mcpServers"] = new JsonArray() };
            if (name == "claude-acp")
                create["_meta"] = JsonNode.Parse("""{"claudeCode":{"options":{"model":"haiku"}}}""");
            var result = await user.Rpc.SendRequestAsync("session/new", create, ct);
            root = (string)result!["sessionId"]!;
            Assert.AreEqual(true, (bool?)result["_meta"]?[GorynychProtocol.MetaSessionSteering]);
            first = await PilotSend(user, root, ct, prompt);
            await LinkHarness.Until(() => PilotRunning(user, root), "live foreground", 60000).WaitAsync(ct);
            var request = Prompt(correction, root);
            request["_meta"] = new JsonObject
            {
                ["steering"] = new JsonObject { ["idleBehavior"] = "promptRequired" },
                [GorynychProtocol.MetaPromptId] = Guid.NewGuid().ToString(),
            };
            var injecting = user.Rpc.SendRequestAsync(GorynychProtocol.MethodSteering, request, ct);
            await observer.Resume(root, ct);
            var answer = await injecting;
            Assert.AreEqual("injected", (string?)answer?["outcome"]);
            Assert.IsNull(answer?["_meta"]?[SteeringId]);
            await user.WaitForTurn(ct);
            var receipt = JsonNode.Parse(File.ReadLines(Path.Combine(home, "steers.jsonl")).Single());
            Assert.AreEqual("injected", (string?)receipt?["outcome"]);
            input = (string)receipt!["id"]!;
            Assert.IsFalse(string.IsNullOrWhiteSpace(input));
            Assert.AreNotEqual(first, input);
            await LinkHarness.Until(() => Heard(observer), "correction visible to second reader", 30000).WaitAsync(ct);
            Check(user);
            Check(observer);
            await lab.CheckHostAsync(observer, 1, ct);
            Console.WriteLine($"root={root} first={first} steer={input} answer={code}");
        }
        await lab.StopAsync(false);
        lab.CheckDisk(code, prompt, correction);
        await using var cold = new ProcessLab(name, home, root, NativeProcessTrace(home, entry, root))
        {
            PilotViewers = [root],
        };
        await cold.StartAsync(PilotMode, ct);
        await using (var reader = await cold.ClientAsync(PilotMode, false, ct))
        await using (var editor = await cold.ClientAsync(PilotMode, true, ct))
        {
            await Task.WhenAll(reader.Resume(root, ct), editor.Resume(root, ct));
            Check(reader);
            Check(editor);
        }
        await cold.StopAsync(false);
        foreach (var method in new[] { "session/new", "session/prompt", GorynychProtocol.MethodSteering, "session/resume" })
            Assert.HasCount(1, cold.Calls(method), method);
        Assert.IsEmpty(cold.Calls("session/cancel"));
        cold.CheckDisk(code, prompt, correction);

        bool Heard(ProcessReader client) => NativeMessages(client.Rows).Any(m =>
            m.Kind == "agent_message" && m.Text.Contains(code, StringComparison.Ordinal));
        void Check(ProcessReader client)
        {
            var rows = NativeMessages(client.Rows, trim: false);
            var users = rows.Where(m => m.Kind == "user_message").ToArray();
            Assert.HasCount(2, users);
            Assert.AreEqual(("user_message", first, prompt), users[0]);
            Assert.AreEqual(("user_message", input, correction), users[1]);
            Assert.IsTrue(Heard(client));
        }
    }
}
