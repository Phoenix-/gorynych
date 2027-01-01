using System.Text.Json.Nodes;
using Gorynych.Acp.JsonRpc;
using Gorynych.Service;
using Gorynych.Service.Hosts;

namespace Gorynych.Tests;

public sealed partial class ClientV2FaceTests
{
    [TestMethod]
    [DataRow("parallel")]
    [DataRow("closed")]
    [DataRow("reopened")]
    [DataRow("disconnected")]
    [DataRow("after-first")]
    [DataRow("after-marker")]
    [DataRow("slow-reader")]
    [DataRow("no-capability")]
    public async Task NativeHistoryDuringHostRead(string route)
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var ct = limit.Token;
        var dir = TestDirs.New();
        var script = new NativeHistoryCase("changes");
        var held = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        int resumes = 0;
        var source = new ScriptedAdapter("codex-acp", async (peer, req, _) =>
        {
            if (req.Method == "initialize") return AdapterReceiptInit();
            if (req.Method == "session/close") return new JsonObject();
            if (req.Method != "session/resume") throw new JsonRpcException(JsonRpcException.MethodNotFound, req.Method);
            Interlocked.Increment(ref resumes);
            return await script.RespondAsync(req.Params!, json =>
                peer.Rpc.SendNotificationAsync("session/update", new JsonObject
                {
                    ["sessionId"] = Session, ["update"] = JsonNode.Parse(json),
                }));
        });
        var adapter = new V2Upstream(source, ingress: script.Ingress);
        var hosts = new InProcessHosts(_ => adapter)
        {
            Ingress = route == "no-capability" ? null : script.Ingress,
            HoldBack = line =>
            {
                if (!line.Contains(NativeHostRead.Key) || !line.Contains("\"rows\"")) return false;
                held.TrySetResult();
                return true;
            },
        };
        await using var service = new Conductor(new ConductorOptions
        {
            DataDirectory = dir, ServiceId = "race", AcpV2 = true, Hosts = hosts, HostToken = InProcessHosts.Token,
            NativeHistoryRootForTests = Session,
        }, [adapter]);
        hosts.Service = service;
        service.Store.Update(Session, adapter.Name, r => { r.Cwd = dir; r.Draft = false; }, durable: true);
        var duringOutput = route is "after-first" or "after-marker" or "slow-reader";
        var wire = duringOutput ? new Wire(service, "paused reader") : null;
        await using var a = await ConnectAsync(service, 2, ct, wire: wire);
        await using var b = await ConnectAsync(service, 2, ct);
        var sent = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var pauseAt = route == "after-marker" ? "replay_complete" : "user_message";
        wire?.AfterWriteToLink(async line =>
        {
            if (line.Contains(pauseAt) && sent.TrySetResult()) await release.Task.WaitAsync(ct);
        });
        var first = a.Rpc.SendRequestAsync("session/resume", NativeHistoryCase.Request(), ct);
        if (route == "no-capability")
        {
            await Assert.ThrowsExactlyAsync<JsonRpcException>(() => first.WaitAsync(ct));
            Assert.IsEmpty(a.RoutedRows);
            Assert.AreEqual(0, resumes);
            Assert.IsFalse(held.Task.IsCompleted);
            return;
        }
        await held.Task.WaitAsync(ct);
        var host = service.Agent(adapter.Name);
        var rpc = host.RouteOf(Session)!.Rpc;
        Task? second = null;
        try
        {
            Assert.IsEmpty(a.RoutedRows);
            if (route == "parallel")
            {
                second = b.Rpc.SendRequestAsync("session/resume", NativeHistoryCase.Request(), ct);
                await LinkHarness.Until(() => service.Feed(Session).Users >= 2, "both readers admitted").WaitAsync(ct);
                Assert.IsEmpty(b.RoutedRows);
            }
            else if (route == "disconnected") hosts.WireOf(hosts[adapter.Name]).Break();
            else if (!duringOutput)
            {
                host.MarkClosed(Session, rpc);
                if (route == "reopened") host.MarkLive(Session, rpc);
            }
            Assert.AreEqual(1, Volatile.Read(ref resumes));
        }
        finally { if (route != "disconnected") await hosts.LetGoAsync(); }

        if (duringOutput)
        {
            try
            {
                await sent.Task.WaitAsync(ct);
                if (route == "slow-reader")
                {
                    second = b.Rpc.SendRequestAsync("session/resume", NativeHistoryCase.Request(), ct);
                    await second.WaitAsync(ct);
                    Assert.IsFalse(first.IsCompleted);
                }
                else
                {
                    host.MarkClosed(Session, rpc);
                    host.MarkLive(Session, rpc);
                }
            }
            finally { release.TrySetResult(); }
        }
        if (route is "parallel" or "slow-reader")
        {
            await Task.WhenAll(first, second!).WaitAsync(ct);
            NativeHistoryCase.Exact(a, script.Source(1));
            NativeHistoryCase.Exact(b, script.Source(2));
        }
        else
        {
            await Assert.ThrowsExactlyAsync<JsonRpcException>(() => first.WaitAsync(ct));
            if (duringOutput)
            {
                var old = script.Source(1);
                var through = old.FindIndex(r => (string?)r["sessionUpdate"] == pauseAt);
                NativeHistoryCase.Exact(a, old.GetRange(0, through + 1));
            }
            else Assert.IsEmpty(a.RoutedRows);
            Assert.AreEqual(1, resumes);
            if (route != "disconnected")
            {
                await b.Rpc.SendRequestAsync("session/resume", NativeHistoryCase.Request(), ct);
                NativeHistoryCase.Exact(b, script.Source(2));
            }
        }
        Assert.AreEqual(route == "disconnected" ? 1 : 2, resumes);
        Assert.IsEmpty(service.Feed(Session).Clients());
        Assert.IsFalse(File.Exists(Path.Combine(dir, "journal", SessionJournal.FileNameFor(Session))));
        lock (source.Methods)
            Assert.IsFalse(source.Methods.Any(m => m is "session/new" or "session/prompt" || m.Contains("steer")));
    }
}
