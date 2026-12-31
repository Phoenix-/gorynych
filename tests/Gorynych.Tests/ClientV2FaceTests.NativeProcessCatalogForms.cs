using System.Collections.Concurrent;
using System.Text.Json.Nodes;
using Gorynych.Acp.JsonRpc;
using Gorynych.Acp.Hosting;
using Gorynych.Service;

namespace Gorynych.Tests;

public sealed partial class ClientV2FaceTests
{
    [TestMethod]
    public async Task NativeCatalogKnowsReturningAsyncFormsBeforeTheirHandlersRun()
    {
        await using var lab = new NativeSessionLab(process: true, catalog: true);
        await using var owner = new JsonRpcConnection(Stream.Null, Stream.Null, "owner");
        await using var other = new JsonRpcConnection(Stream.Null, Stream.Null, "other");
        var feed = lab.Feed;
        JsonRpcRequest Arrive(int id, string method = "elicitation/create")
        {
            var request = new JsonRpcRequest(id, method, new JsonObject
            {
                ["sessionId"] = Session, ["mode"] = "form", ["requestedSchema"] = new JsonObject(),
                ["_meta"] = JsonNode.Parse("""{"codex":{"delivery":"async"}}"""),
            });
            lab.Service.OnAgentRequestArrived(lab.Host, request, owner);
            return request;
        }

        var first = Arrive(1);
        var next = Arrive(2);
        Assert.AreEqual(2, feed.Asking);
        Assert.AreEqual(0, feed.PendingRequests);
        Assert.IsTrue(feed.QuestionsAllowReplay(owner));
        Assert.IsFalse(feed.QuestionsAllowReplay(other));
        Assert.IsFalse(feed.QuestionsAllowReplay(null));
        var approval = Arrive(3, "session/request_permission");
        Assert.IsFalse(feed.QuestionsAllowReplay(owner));
        lab.Service.OnAgentRequestDone(approval);
        lab.Service.OnAgentRequestDone(first);
        Assert.IsTrue(feed.QuestionsAllowReplay(owner));
        using var stop = new CancellationTokenSource();
        var local = feed.AskClientsAsync("session/request_permission", (_, _) => Task.FromResult(true), stop.Token);
        Assert.IsFalse(feed.QuestionsAllowReplay(owner), "A local permission still blocks replay.");
        stop.Cancel();
        await Assert.ThrowsAsync<OperationCanceledException>(() => local);
        Assert.IsTrue(feed.QuestionsAllowReplay(owner));
        lab.Service.OnAgentRequestDone(next);
        Assert.AreEqual(0, feed.Asking);
        Assert.IsTrue(feed.QuestionsAllowReplay(other));
    }

    [TestMethod, DoNotParallelize]
    [DataRow("codex-acp", true, false, "async")]
    [DataRow("codex-acp", true, true, "async")]
    [DataRow("codex-acp", false, false, "async")]
    [DataRow("codex-acp", false, true, "async")]
    [DataRow("codex-acp", true, false, "plain-reader")]
    [DataRow("codex-acp", true, false, "tool")]
    [DataRow("codex-acp", true, false, "request")]
    [DataRow("codex-acp", true, false, "blocking")]
    [DataRow("codex-acp", true, false, "mixed")]
    [DataRow("claude-acp", true, false, "async")]
    public async Task NativeProcessCatalogReopensWithAnAsyncForm(string name, bool peers, bool restart, string style)
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        var ct = limit.Token;
        var sample = new PilotCase();
        var root = sample.First;
        await using var lab = sample.Prepare(name);
        SetupPair(sample, lab, large: true);
        lab.ConfigureCatalog(peers: peers);
        // A surviving host validates the MCP command against its own executable
        // path. Rehearse a real in-place update in a fresh test directory.
        if (restart && Environment.GetEnvironmentVariable("GORYNYCH_TEST_CATALOG_PREVIOUS_EXE") is { } old)
        {
            var install = Directory.CreateDirectory(Path.Combine(sample.Home, "install"));
            lab.CatalogServiceCopy = Path.Combine(install.FullName, TestDirs.Exe("Gorynych.Service"));
            File.Copy(old, lab.CatalogServiceCopy);
        }
        var marker = Path.Combine(sample.Home, "form-on-prompt");
        var receipts = Path.Combine(sample.Home, "form-replies.jsonl");
        File.WriteAllText(marker, style == "plain-reader" ? "async" : style);
        await lab.StartAsync(CatalogMode, ct);
        var first = new ConcurrentQueue<JsonNode>();
        var second = new ConcurrentQueue<JsonNode>();
        var answer = new TaskCompletionSource<JsonNode?>(TaskCreationOptions.RunContinuationsAsynchronously);
        void Listen(ProcessReader client, ConcurrentQueue<JsonNode> forms)
        {
            client.Rpc.RequestHandler = (req, token) =>
            {
                if (req.Method != "elicitation/create") throw new InvalidOperationException(req.Method);
                forms.Enqueue(req.Params!);
                return answer.Task.WaitAsync(token);
            };
        }

        await using (var user = await lab.ClientAsync(CatalogMode, true, ct, forms: true))
        {
            Listen(user, first);
            await user.Resume(root, ct);
            if (peers) await PeerStatus(user, 1, ct);
            await PilotSend(user, root, ct);
            await PilotWait(user, root, "Amber reply 2", ct);
            await user.WaitForTurn(ct);
            await LinkHarness.Until(() => first.Count == (style == "mixed" ? 2 : 1), "open question").WaitAsync(ct);
            File.Delete(marker);
            if (lab.CatalogServiceCopy is not null && OperatingSystem.IsWindows())
            {
                var status = await user.Rpc.SendRequestAsync(GorynychProtocol.MethodStatus, new JsonObject(), ct);
                UpdateCommand.RememberNativeHosts(status!.AsObject(), lab.Data);
            }
        }
        if (restart)
        {
            await lab.StopAsync(restart: true);
            if (lab.CatalogServiceCopy is { } copy)
            {
                File.Move(copy, copy + ".previous");
                if (Environment.GetEnvironmentVariable("GORYNYCH_TEST_NATIVE_EXE") is { } current)
                    File.Copy(current, copy);
                else
                    foreach (var file in Directory.GetFiles(Path.GetDirectoryName(BridgeTests.ServiceExe())!))
                        File.Copy(file, Path.Combine(Path.GetDirectoryName(copy)!, Path.GetFileName(file)));
            }
            await lab.StartAsync(CatalogMode, ct);
        }

        if (style == "plain-reader")
        {
            await using var plain = await lab.ClientAsync(CatalogMode, true, ct);
            await plain.Resume(root, ct);
            await PilotWait(plain, root, "Amber reply 2", ct);
            await PeerStatus(plain, 1, ct);
        }

        await using (var user = await lab.ClientAsync(CatalogMode, true, ct, forms: true))
        {
            Listen(user, second);
            Assert.IsFalse(File.Exists(receipts));
            if (name != "codex-acp" || style is not ("async" or "plain-reader"))
            {
                var error = await Assert.ThrowsExactlyAsync<JsonRpcException>(() => user.Resume(root, ct));
                StringAssert.Contains(error.Message, "complete replay");
                Assert.IsEmpty(second);
                Assert.HasCount(1, lab.Calls("session/resume"));
                return;
            }
            await user.Resume(root, ct);
            await LinkHarness.Until(() => !second.IsEmpty, "same question after replay").WaitAsync(ct);
            Assert.IsTrue(JsonNode.DeepEquals(first.Single(), second.Single()));
            Assert.AreEqual(root, (string?)second.Single()["sessionId"]);
            Assert.AreEqual(PairRows, user.Routed.Count(r => r.Address == root &&
                ((string?)r.Update["messageId"])?.StartsWith("long-", StringComparison.Ordinal) == true));
            await PilotWait(user, root, "Amber reply 2", ct);
            if (peers) await PeerStatus(user, 1, ct);
            if (lab.CatalogServiceCopy is not null && Environment.GetEnvironmentVariable("GORYNYCH_TEST_LEGACY_SETTINGS") == "1")
            {
                // A legacy host could forward a mode change without placing
                // the adapter's response on the stream used for peer access.
                var refused = await Assert.ThrowsExactlyAsync<JsonRpcException>(() =>
                    ChangeSetting(user, root, "mode", "agent-full-access", ct));
                StringAssert.Contains(refused.Message, "host");
                await Assert.ThrowsExactlyAsync<JsonRpcException>(() => user.Rpc.SendRequestAsync("session/set_title",
                    new JsonObject { ["sessionId"] = root, ["title"] = "Unconfirmed" }, ct));
                Assert.IsEmpty(lab.Calls("session/set_config_option"));
                Assert.IsEmpty(lab.Calls("session/set_title"));
            }
            Assert.IsFalse(File.Exists(receipts));
            answer.SetResult(new JsonObject { ["action"] = "accept", ["content"] = new JsonObject { ["answer"] = "yes" } });
            await LinkHarness.Until(() => File.Exists(receipts + ".ready"), "one explicit answer").WaitAsync(ct);
            await PilotSend(user, root, ct);
            await PilotWait(user, root, "Amber reply 3", ct);
            var receipt = JsonNode.Parse(File.ReadLines(receipts).Single())!;
            Assert.AreEqual("yes", (string?)receipt["result"]?["content"]?["answer"]);
            var opens = lab.Calls("session/resume");
            Assert.HasCount(style == "plain-reader" ? 3 : 2, opens);
            Assert.AreEqual(1, opens.Select(o => (int)o["pid"]!).Distinct().Count(), "Keep the adapter that owns the form.");
            Assert.HasCount(2, lab.Calls("session/prompt"));
            Assert.IsEmpty(lab.Calls("session/cancel"));
            Assert.IsEmpty(lab.Calls("session/close"));
        }
        await lab.StopAsync(restart: false);
    }
}
