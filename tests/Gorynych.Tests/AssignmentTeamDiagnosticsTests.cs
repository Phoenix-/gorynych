using System.Text.Json.Nodes;
using Gorynych.Acp;
using Gorynych.Acp.Hosting;
using Gorynych.Acp.JsonRpc;
using Gorynych.Adapters.Codex;
using Gorynych.Service;

namespace Gorynych.Tests;

[TestClass]
public sealed class AssignmentTeamDiagnosticsTests
{
    static readonly TimeSpan Wait = TimeSpan.FromSeconds(20);

    [TestMethod]
    [Timeout(90000, CooperativeCancellation = true)]
    public async Task SevenSessionTeamHasScopedPassiveReasonsAcrossRestart()
    {
        var fake = new FakeAppServer();
        var adapter = new CodexAdapter(new CodexAdapterOptions { Launch = fake.StartAsync, ClientVersion = "test",
            FindHolders = _ => new Dictionary<string, string>(), LocksDirectory = Path.Combine(TestDirs.New(), "no-native-locks") });
        var hosts = new InProcessHosts(_ => adapter); var data = TestDirs.New();
        var service = hosts.Conductor(data, adapter); hosts.Service = service;
        var client = await TestClient.ConnectAsync(service);
        try
        {
            var coordinator = await HostTests.NewSession(client);
            var members = new string[6];
            for (var i = 0; i < members.Length; i++) members[i] = await HostTests.NewSession(client);
            var reviewer1 = members[0]; var reviewer2 = members[1];
            var worker1 = members[2]; var worker2 = members[3]; var worker3 = members[4]; var worker4 = members[5];
            foreach (var id in members) service.Store.Update(id, "codex", r => { r.Draft = false; r.ParentSessionId = coordinator; r.ReportToParent = false; }, durable: true);
            // Keep lifecycle notices pending while measuring diagnostic-only input.
            service.Store.Update(coordinator, "codex", r => { r.Draft = false; r.Hold = new SessionHold(); }, durable: true);
            string Token(string id) => service.Store.Get(id)!.PeerToken ?? throw new InvalidOperationException("Peer token unavailable");
            JsonObject Meta(string id) => new() { [GorynychProtocol.MetaPeerToken] = Token(id) };
            async Task<JsonNode?> Call(string method, JsonObject args) => await client.Rpc.SendRequestAsync(method, args).WaitAsync(Wait);
            async Task<JsonNode?> Read(string id) => await Call(GorynychProtocol.MethodReadAssignment,
                new JsonObject { ["source"] = "delegation", ["assignmentId"] = id, ["_meta"] = Meta(coordinator) });
            async Task<JsonNode?> List() => await Call(GorynychProtocol.MethodListAssignments, new JsonObject { ["_meta"] = Meta(coordinator) });
            string Generation(string id, string participant) => (string)service.ReplyMailbox.FindAssignment(id, participant)!["generation"]!;
            void FixtureAssignment(string id, string parent, string child)
            {
                service.ReplyMailbox.Accept(id, parent, child, "fixture work", delegation: true);
                service.ReplyMailbox.MarkStarted(id, child); service.ReplyMailbox.MarkDelivered(id, child);
            }
            await LegacyDelegationFixture.AcceptAsync(service, new JsonObject { ["sessionId"] = worker4, ["text"] = "only intentional native prompt",
                ["_meta"] = new JsonObject { [GorynychProtocol.MetaPeerToken] = Token(coordinator), [GorynychProtocol.MetaMessageRequestId] = "worker4" } });
            await LinkHarness.Until(() => (string?)service.ReplyMailbox.FindAssignment("worker4", coordinator)?["delivery"] == "delivered", "worker4 delivery").WaitAsync(Wait);
            await LinkHarness.Until(() => service.Feed(worker4).TurnGate.CurrentCount == 1, "worker4 terminal").WaitAsync(Wait);
            var route = service.Agents["codex"].RouteOf(worker4)!; var before = service.Feed(worker4).HostCursor(route.HostId!);
            await fake.Rpc!.SendNotificationAsync("thread/status/changed", new JsonObject { ["threadId"] = worker4,
                ["status"] = new JsonObject { ["type"] = "idle" } });
            await LinkHarness.Until(() => service.Feed(worker4).HostCursor(route.HostId!) > before, "worker4 strict idle").WaitAsync(Wait);
            FixtureAssignment("review1", coordinator, reviewer1); FixtureAssignment("review2", coordinator, reviewer2);
            FixtureAssignment("worker1", coordinator, worker1); FixtureAssignment("worker2", coordinator, worker2); FixtureAssignment("worker3", coordinator, worker3);
            service.ReplyMailbox.TransitionAssignment("worker1", worker1, 1, "user-action", "blocked", "Waiting for user action", generation: Generation("worker1", worker1));
            async Task Verify(bool fresh)
            {
                var page = await List(); var items = page!["items"]!.AsArray(); Assert.AreEqual(6, items.Count);
                var expected = new Dictionary<string, string> { ["review1"] = "no_correlated_execution", ["review2"] = "no_correlated_execution",
                    ["worker1"] = "explicit_blocked", ["worker2"] = "no_correlated_execution", ["worker3"] = "no_correlated_execution",
                    ["worker4"] = "no_correlated_execution" };
                foreach (var pair in expected)
                {
                    var item = items.Single(x => (string?)x?["assignmentId"] == pair.Key)!;
                    Assert.AreEqual(pair.Value, (string?)item["diagnostic"]!["reasonCode"], pair.Key);
                    Assert.AreEqual(pair.Value, (string?)(await Read(pair.Key))!["diagnostic"]!["reasonCode"], pair.Key);
                }
                Assert.IsFalse(items.Any(x => (string?)x?["assignmentId"] == "private-w2-w3"));
                Assert.AreEqual("blocked", (string?)(await Read("worker1"))!["status"]);
                var inputs = fake.All("turn/start");
                Assert.AreEqual(1, inputs.Length, "diagnostic reads and fixture setup do not dispatch native prompts");
                Assert.AreEqual(worker4, (string?)inputs[0]["threadId"]);
                StringAssert.Contains(inputs[0]["input"]!.ToJsonString(), "only intentional native prompt");
            }
            await Verify(false);
            await HostTests.RestartAsync(service); await client.DisposeAsync(); await HostTests.GoneAsync(service, null, hosts);
            service = HostTests.Next(data, hosts, null, adapter); client = await TestClient.ConnectAsync(service);
            await Verify(true);
        }
        finally { await client.DisposeAsync(); await service.DisposeAsync(); }
    }
}
