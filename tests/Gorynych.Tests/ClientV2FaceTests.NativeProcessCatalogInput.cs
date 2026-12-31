using System.Text.Json.Nodes;
using Gorynych.Acp.JsonRpc;
using Gorynych.Service;

namespace Gorynych.Tests;

public sealed partial class ClientV2FaceTests
{
    [TestMethod]
    public void NativeCancelNeedsTheExactCurrentCapability()
    {
        var transcript = new NativeTranscript("root", follow: true, work: true, streaming: true);
        void Patch(string session, string json, bool writable = true)
        {
            var raw = JsonNode.Parse(json)!.AsObject();
            var frame = new NativeTranscript.Frame(session, (string)raw["sessionUpdate"]!, new());
            transcript.ProjectCancellation(frame, raw, writable);
            if (!writable) Assert.IsNull(frame.Value["capabilities"]);
        }
        const string terminal = """{"sessionUpdate":"terminal_update","terminalId":"id","capabilities":{"cancel":{}}}""";
        const string tool = """{"sessionUpdate":"tool_call_update","toolCallId":"id","capabilities":{"cancel":{}}}""";
        Patch("root", terminal, writable: false);
        Assert.IsFalse(transcript.CanCancel("root", "terminalId", "id"));
        Patch("root", terminal);
        Patch("child", tool);
        Patch("root", """{"sessionUpdate":"terminal_update","terminalId":"id","title":"changed"}""");
        Assert.IsTrue(transcript.CanCancel("root", "terminalId", "id"));
        Assert.IsFalse(transcript.CanCancel("root", "toolCallId", "id"));
        Patch("root", """{"sessionUpdate":"terminal_update","terminalId":"id","capabilities":null}""");
        Assert.IsFalse(transcript.CanCancel("root", "terminalId", "id"));
        Patch("root", terminal);
        Patch("root", """{"sessionUpdate":"state_update","state":"idle","background":[]}""");
        Assert.IsFalse(transcript.CanCancel("root", "terminalId", "id"));
        Assert.IsTrue(transcript.CanCancel("child", "toolCallId", "id"));
        Patch("child", """{"sessionUpdate":"tool_call_update","toolCallId":"id","status":"failed"}""");
        Assert.IsFalse(transcript.CanCancel("child", "toolCallId", "id"));
    }

    [TestMethod, DoNotParallelize]
    [DataRow("codex-acp", true)]
    [DataRow("claude-acp", true)]
    [DataRow("codex-acp", false)]
    public async Task NativeProcessCatalogRichInput(string name, bool enabled)
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        var ct = limit.Token;
        var sample = new PilotCase();
        await using var lab = sample.Prepare(name);
        lab.ConfigureCatalog(peers: false);
        if (enabled) File.WriteAllText(Path.Combine(sample.Home, "rich-input"), "");
        await lab.StartAsync(CatalogMode, ct);
        await using (var user = await lab.ClientAsync(CatalogMode, true, ct))
        {
            var root = sample.First;
            await user.Resume(root, ct);
            Task<JsonNode?> Send(JsonArray blocks) => user.Rpc.SendRequestAsync("session/prompt",
                new JsonObject { ["sessionId"] = root, ["prompt"] = blocks.DeepClone() }, ct);
            var mixed = JsonNode.Parse("""[{"type":"text","text":"read "},{"type":"image","data":"AQID","mimeType":"image/png"},{"type":"resource_link","name":"a","uri":"file:///a"},{"type":"resource","resource":{"uri":"file:///b","text":"body"}}]""")!.AsArray();
            if (enabled)
            {
                await LinkHarness.Until(() => user.Rows.Any(r => (string?)r["availableCommands"]?[0]?["name"] == "help"), "command list").WaitAsync(ct);
                mixed[1]!["data"] = new string('A', 1100000);
                var accepted = await Send(mixed);
                Assert.AreEqual("input-2", (string?)accepted?["messageId"]);
                await PilotWait(user, root, "Amber reply 2", ct);
                Assert.IsTrue(user.Rows.Any(row => (string?)row["messageId"] == "input-2" && JsonNode.DeepEquals(row["content"], mixed)));
                Assert.IsTrue(JsonNode.DeepEquals(lab.Calls("session/prompt").Single()["params"]!["prompt"], mixed));
            }
            else await Assert.ThrowsExactlyAsync<JsonRpcException>(() => Send(mixed));
            foreach (var bad in new[] { """[{"type":"audio","data":"AQID","mimeType":"audio/wav"}]""",
                """[{"type":"image","data":"!","mimeType":"image/png"}]""", """[{"type":"unknown"}]""",
                """[{"type":"resource","resource":{"uri":"file:///x","blob":"!"}}]""" })
                await Assert.ThrowsExactlyAsync<JsonRpcException>(() => Send(JsonNode.Parse(bad)!.AsArray()));
            var command = JsonNode.Parse("""[{"type":"text","text":"/help"}]""")!.AsArray();
            await Send(command);
            await PilotWait(user, root, enabled ? "Amber reply 3" : "Amber reply 2", ct);
            Assert.HasCount(enabled ? 2 : 1, lab.Calls("session/prompt"));
            Assert.IsTrue(JsonNode.DeepEquals(command, lab.Calls("session/prompt").Last()["params"]!["prompt"]));
            Assert.IsInstanceOfType<JsonObject>(user.PromptCaps?["image"]);
            Assert.IsInstanceOfType<JsonObject>(user.PromptCaps?["embeddedContext"]);
            Assert.IsNull(user.PromptCaps?["audio"]);
            if (enabled)
            {
                var created = await PilotNew(user, lab.Workspace, ct);
                await LinkHarness.Until(() => user.Routed.Any(r => r.Address == created &&
                    (string?)r.Update["availableCommands"]?[0]?["name"] == "help"), "created commands").WaitAsync(ct);
                var image = new JsonArray(mixed[1]!.DeepClone());
                await user.Rpc.SendRequestAsync("session/prompt", new JsonObject { ["sessionId"] = created, ["prompt"] = image }, ct);
                await PilotWait(user, created, "New sample 5 reply 1", ct);
            }
        }
        await lab.StopAsync(restart: false);
    }

    [TestMethod, DoNotParallelize]
    [DataRow("codex-acp", "terminal/cancel", "terminalId", false)]
    [DataRow("claude-acp", "tool_call/cancel", "toolCallId", false)]
    [DataRow("claude-acp", "terminal/cancel", "terminalId", true)]
    [DataRow("claude-acp", "tool_call/cancel", "toolCallId", true)]
    public async Task NativeProcessCatalogTargetedCancel(string name, string method, string field, bool child)
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        var ct = limit.Token;
        var sample = new PilotCase();
        await using var lab = sample.Prepare(name);
        lab.ConfigureCatalog(peers: false);
        File.WriteAllText(Path.Combine(sample.Home, "targeted"), "");
        if (child) File.WriteAllText(Path.Combine(sample.Home, "target-child"), "");
        await lab.StartAsync(CatalogMode, ct);
        await using (var user = await lab.ClientAsync(CatalogMode, true, ct))
        {
            var root = sample.First;
            await user.Resume(root, ct);
            Task<JsonNode?> Stop(string address, string id) => user.Rpc.SendRequestAsync(method,
                new JsonObject { ["sessionId"] = address, [field] = id }, ct);
            await PilotSend(user, root, ct);
            var address = child ? root + "-child" : root;
            await LinkHarness.Until(() => user.Routed.Any(r => r.Address == address && r.Update[field] is not null &&
                r.Update["capabilities"]?["cancel"] is JsonObject), "work").WaitAsync(ct);
            await using var other = await lab.ClientAsync(CatalogMode, false, ct);
            await Assert.ThrowsExactlyAsync<JsonRpcException>(() => other.Rpc.SendRequestAsync(method,
                new JsonObject { ["sessionId"] = address, [field] = "same" }, ct));
            await Assert.ThrowsExactlyAsync<JsonRpcException>(() => Stop(sample.Second, "same"));
            await Assert.ThrowsExactlyAsync<JsonRpcException>(() => Stop(root, "unknown"));
            Assert.IsEmpty(lab.Calls(method));
            await Stop(address, "same");
            await LinkHarness.Until(() => user.Routed.Any(r => r.Address == address && r.Update[field] is not null &&
                (r.Update["exitStatus"] is not null || (string?)r.Update["status"] == "cancelled")), "work stopped").WaitAsync(ct);
            await Assert.ThrowsExactlyAsync<JsonRpcException>(() => Stop(address, "same"));
            var sent = lab.Calls(method).Single()["params"]!;
            Assert.AreEqual(address, (string?)sent["sessionId"]);
            Assert.AreEqual("same", (string?)sent[field]);
            Assert.IsNull(sent["_meta"]);
            Assert.IsEmpty(lab.Calls("session/cancel"));
            await user.Rpc.SendNotificationAsync("session/cancel", new JsonObject { ["sessionId"] = root });
            await user.WaitForTurn(ct);
        }
        await lab.StopAsync(restart: false);
    }
}
