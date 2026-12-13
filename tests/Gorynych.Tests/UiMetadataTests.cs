using System.Text.Json.Nodes;
using Gorynych.Acp;
using Gorynych.Acp.Hosting;
using Gorynych.Acp.JsonRpc;
using Gorynych.Service;

namespace Gorynych.Tests;

[TestClass]
public sealed class UiMetadataTests
{
    [TestMethod]
    public void SqliteUiStoreSkipsAnUnchangedAttributePatch()
    {
        var dir = TestDirs.New(); var path = Path.Combine(dir, "ui.json"); var db = Path.Combine(dir, "gorynych.db");
        var store = new UiMetadataStore(path, sqliteDatabase: db);
        var patch = new JsonObject { ["label"] = "\u041c\u0435\u0442\u043a\u0430" };
        store.Patch("s", patch);
        store.SqliteForTests!.BeforeCommitForTests = () => Assert.Fail("An identical patch must not commit");
        Assert.IsTrue(JsonNode.DeepEquals(patch, store.Patch("s", patch)));
        using var connection = StorageDatabase.Open(db);
        StringAssert.Contains((string)StorageDatabase.Scalar(connection, "SELECT payload_json FROM ui_sessions WHERE session_id='s'")!, (string)patch["label"]!);
    }

    [TestMethod]
    public void StaleSqliteUiStoreCannotSkipAnUnchangedAttributePatch()
    {
        var dir = TestDirs.New(); var path = Path.Combine(dir, "ui.json"); var db = Path.Combine(dir, "gorynych.db");
        var first = new UiMetadataStore(path, sqliteDatabase: db);
        var old = new JsonObject { ["label"] = "old" };
        first.Patch("s", old);
        var stale = new UiMetadataStore(path, sqliteDatabase: db);
        first.Patch("s", new JsonObject { ["label"] = "new" });

        Assert.ThrowsExactly<InvalidOperationException>(() => stale.Patch("s", old));
        Assert.AreEqual("new", (string?)new UiMetadataStore(path, sqliteDatabase: db).Get("s")["label"]);
    }
    [TestMethod]
    public void SqliteUiStoreRejectsStaleWriterAndKeepsGroupDeletionAtomic()
    {
        var dir = TestDirs.New(); var path = Path.Combine(dir, "ui.json"); var db = Path.Combine(dir, "gorynych.db");
        var first = new UiMetadataStore(path, sqliteDatabase: db);
        first.Set("p", "group", "Group");
        first.SetInitial("s", JsonNode.Parse("""{"gorynych/group":{"groupId":"group"}}""")!.AsObject());
        var stale = new UiMetadataStore(path, sqliteDatabase: db);
        first.Delete("p", "group", out var changed); Assert.IsTrue(changed);
        Assert.ThrowsExactly<InvalidOperationException>(() => stale.Patch("s", new JsonObject { ["label"] = "stale" }));
        var reopened = new UiMetadataStore(path, sqliteDatabase: db);
        Assert.AreEqual(0, reopened.List("p").Count); Assert.IsNull(reopened.Get("s")["gorynych/group"]);
        Assert.IsNull(reopened.Get("s")["label"]);
    }
    [TestMethod]
    public async Task LegacyMergePatchPreservesProjectAndHiddenModernGroup()
    {
        var agent = new LifecycleAgent("kimi", canDelete: true);
        await using var service = new Conductor(new ConductorOptions { DataDirectory = TestDirs.New(), ServiceId = "t", PeerServerCommand = ["svc", "peers"] }, [agent.Adapter]);
        await using var legacy = await TestClient.ConnectAsync(service, agent: "kimi");
        await using var modern = await TestClient.ConnectAsync(service, agent: "kimi", serviceGroups: true);
        foreach (var id in new[] { "a", "b" }) await legacy.Rpc.SendRequestAsync(GorynychProtocol.MethodGroupsSet, new JsonObject { ["projectKey"] = "p", ["groupId"] = id, ["name"] = id });
        var session = await legacy.Rpc.RequestAsync<NewSessionRequest, NewSessionResponse>(AcpMethods.Agent.SessionNew, new NewSessionRequest { Cwd = Path.GetTempPath(), McpServers = [], Meta = new JsonObject { [GorynychProtocol.MetaAttributes] = JsonNode.Parse("""{"gorynych/group":{"projectKey":"p","groupId":"a"}}""") } });
        await modern.Rpc.RequestAsync<LoadSessionRequest, LoadSessionResponse>(AcpMethods.Agent.SessionLoad, new LoadSessionRequest { SessionId = session.SessionId, Cwd = Path.GetTempPath(), McpServers = [] });
        await legacy.Rpc.RequestAsync<PromptRequest, PromptResponse>(AcpMethods.Agent.SessionPrompt, new PromptRequest { SessionId = session.SessionId, Prompt = [new TextContent { Text = "hello" }] });
        var result = await legacy.Rpc.SendRequestAsync(GorynychProtocol.MethodAttributesPatch, new JsonObject { ["sessionId"] = session.SessionId, ["patch"] = JsonNode.Parse("""{"gorynych/group":{"groupId":"b"}}""") });
        Assert.IsTrue(JsonNode.DeepEquals(result!["attributes"]![GorynychProtocol.MetaGroup], JsonNode.Parse("""{"projectKey":"p","groupId":"b"}""")));
        for (int i = 0; i < 100 && !modern.Snapshot().Any(x => (string?)x["_meta"]?[GorynychProtocol.MetaAttributes]?[GorynychProtocol.MetaGroup]?["groupId"] == "b"); i++) await Task.Delay(20);
        Assert.IsTrue(modern.Snapshot().Any(x => JsonNode.DeepEquals(x["_meta"]?[GorynychProtocol.MetaAttributes]?[GorynychProtocol.MetaGroup], JsonNode.Parse("""{"groupId":"b"}"""))));
        Assert.IsTrue(legacy.Snapshot().Any(x => JsonNode.DeepEquals(x["_meta"]?[GorynychProtocol.MetaAttributes]?[GorynychProtocol.MetaGroup], JsonNode.Parse("""{"projectKey":"p","groupId":"b"}"""))));
        var oldList = await legacy.Rpc.RequestAsync<ListSessionsRequest, ListSessionsResponse>(AcpMethods.Agent.SessionList, new ListSessionsRequest());
        var newList = await modern.Rpc.RequestAsync<ListSessionsRequest, ListSessionsResponse>(AcpMethods.Agent.SessionList, new ListSessionsRequest());
        Assert.IsTrue(JsonNode.DeepEquals(oldList.Sessions.Single().Meta![GorynychProtocol.MetaAttributes]![GorynychProtocol.MetaGroup], JsonNode.Parse("""{"projectKey":"p","groupId":"b"}""")));
        Assert.IsTrue(JsonNode.DeepEquals(newList.Sessions.Single().Meta![GorynychProtocol.MetaAttributes]![GorynychProtocol.MetaGroup], JsonNode.Parse("""{"groupId":"b"}""")));
        await modern.Rpc.SendRequestAsync(GorynychProtocol.MethodGroupsSet, new JsonObject { ["groupId"] = "private", ["name"] = "Private" });
        await modern.Rpc.SendRequestAsync(GorynychProtocol.MethodAttributesPatch, new JsonObject { ["sessionId"] = session.SessionId, ["patch"] = JsonNode.Parse("""{"gorynych/group":{"groupId":"private"}}""") });
        result = await legacy.Rpc.SendRequestAsync(GorynychProtocol.MethodAttributesPatch, new JsonObject { ["sessionId"] = session.SessionId, ["patch"] = new JsonObject { ["label"] = "kept" } });
        Assert.IsNull(result!["attributes"]![GorynychProtocol.MetaGroup]);
        result = await modern.Rpc.SendRequestAsync(GorynychProtocol.MethodAttributesGet, new JsonObject { ["sessionId"] = session.SessionId });
        Assert.AreEqual("private", (string?)result!["attributes"]![GorynychProtocol.MetaGroup]!["groupId"]);
        Assert.AreEqual("kept", (string?)result["attributes"]!["label"]);
    }

    [TestMethod]
    public async Task Protocol_ServiceAndLegacyGroupsAreIsolatedByAliases()
    {
        var directory = TestDirs.New();
        File.WriteAllText(Path.Combine(directory, "ui-metadata.json"), """{"projects":{"a":{"same":"Alpha"},"b":{"same":"Beta"}},"sessions":{}}""");
        var agent = new LifecycleAgent("kimi", canDelete: true);
        await using var conductor = new Conductor(new ConductorOptions { DataDirectory = directory, ServiceId = "t", PeerServerCommand = ["svc", "peers"] }, [agent.Adapter]);
        await using var modern = await TestClient.ConnectAsync(conductor, agent: "kimi", serviceGroups: true);
        await using var legacy = await TestClient.ConnectAsync(conductor, agent: "kimi");
        Assert.AreEqual(true, (bool?)modern.Initialized!.AgentCapabilities!.Meta![GorynychProtocol.CapServiceGroups]);
        var all = await modern.Rpc.SendRequestAsync(GorynychProtocol.MethodGroupsList, new JsonObject());
        Assert.AreEqual(2, all!["groups"]!.AsArray().Count);
        var bId = conductor.UiMetadata.ResolveLegacyGroup("b", "same")!;
        Assert.AreNotEqual("same", bId);
        await modern.Rpc.SendRequestAsync(GorynychProtocol.MethodGroupsSet, new JsonObject { ["groupId"] = bId, ["name"] = "From modern" });
        for (int i = 0; i < 100; i++)
        {
            bool received; lock (legacy.Notices) received = legacy.NoticePayloads.Any(n => n.Method == GorynychProtocol.MethodGroupsChanged && JsonNode.DeepEquals(n.Params, new JsonObject { ["projectKey"] = "b" }));
            if (received) break;
            await Task.Delay(20);
        }
        lock (legacy.Notices) Assert.IsTrue(legacy.NoticePayloads.Any(n => n.Method == GorynychProtocol.MethodGroupsChanged && JsonNode.DeepEquals(n.Params, new JsonObject { ["projectKey"] = "b" })));
        await legacy.Rpc.SendRequestAsync(GorynychProtocol.MethodGroupsSet, new JsonObject { ["projectKey"] = "b", ["groupId"] = "same", ["name"] = "Renamed" });
        all = await modern.Rpc.SendRequestAsync(GorynychProtocol.MethodGroupsList, new JsonObject());
        Assert.AreEqual("Alpha", (string?)all!["groups"]!.AsArray().Single(x => (string?)x!["groupId"] == "same")!["name"]);
        Assert.AreEqual("Renamed", (string?)all["groups"]!.AsArray().Single(x => (string?)x!["groupId"] == bId)!["name"]);
        var created = await legacy.Rpc.RequestAsync<NewSessionRequest, NewSessionResponse>(AcpMethods.Agent.SessionNew, new NewSessionRequest { Cwd = Path.GetTempPath(), McpServers = [], Meta = new JsonObject { [GorynychProtocol.MetaAttributes] = JsonNode.Parse("""{"gorynych/group":{"projectKey":"b","groupId":"same"}}""") } });
        var attrs = await legacy.Rpc.SendRequestAsync(GorynychProtocol.MethodAttributesGet, new JsonObject { ["sessionId"] = created.SessionId });
        Assert.AreEqual("b", (string?)attrs!["attributes"]![GorynychProtocol.MetaGroup]!["projectKey"]);
        attrs = await modern.Rpc.SendRequestAsync(GorynychProtocol.MethodAttributesGet, new JsonObject { ["sessionId"] = created.SessionId });
        Assert.AreEqual(bId, (string?)attrs!["attributes"]![GorynychProtocol.MetaGroup]!["groupId"]);
        await modern.Rpc.SendRequestAsync(GorynychProtocol.MethodGroupsMove, new JsonObject { ["groupId"] = bId, ["direction"] = "up" });
        all = await modern.Rpc.SendRequestAsync(GorynychProtocol.MethodGroupsList, new JsonObject());
        Assert.AreEqual(bId, (string?)all!["groups"]![0]!["groupId"]);
        for (int i = 0; i < 100 && !modern.Notices.Contains(GorynychProtocol.MethodGroupsChanged); i++) await Task.Delay(20);
        CollectionAssert.Contains(modern.Notices, GorynychProtocol.MethodGroupsChanged);
        for (int i = 0; i < 100 && !legacy.Notices.Contains(GorynychProtocol.MethodGroupsChanged); i++) await Task.Delay(20);
        lock (legacy.Notices) Assert.IsTrue(legacy.NoticePayloads.Any(n => n.Method == GorynychProtocol.MethodGroupsChanged && JsonNode.DeepEquals(n.Params, new JsonObject { ["projectKey"] = "b" })));
        lock (modern.Notices) Assert.IsTrue(modern.NoticePayloads.Any(n => n.Method == GorynychProtocol.MethodGroupsChanged && JsonNode.DeepEquals(n.Params, new JsonObject())));
        await legacy.Rpc.SendRequestAsync(GorynychProtocol.MethodGroupsDelete, new JsonObject { ["projectKey"] = "b", ["groupId"] = "same" });
        all = await modern.Rpc.SendRequestAsync(GorynychProtocol.MethodGroupsList, new JsonObject());
        Assert.AreEqual("same", (string?)all!["groups"]![0]!["groupId"]);
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public void Store_MergesDeletesAndPersistsAtomically(bool sqlite)
    {
        var path = Path.Combine(TestDirs.New(), "ui.json");
        var db = sqlite ? Path.Combine(Path.GetDirectoryName(path)!, "gorynych.db") : null;
        var s = new UiMetadataStore(path, sqliteDatabase: db);
        s.Set("a", "same", "One");
        s.Set("b", "other", "Two");
        s.SetInitial("draft", JsonNode.Parse("""{"gorynych/group":{"projectKey":"a","groupId":"same"},"nested":{"a":1,"b":2}}""")!.AsObject());
        s.Patch("draft", JsonNode.Parse("""{"nested":{"a":null,"c":[1,2]},"other":true}""")!.AsObject());
        s.SetInitial("archived", JsonNode.Parse("""{"gorynych/group":{"projectKey":"b","groupId":"other"}}""")!.AsObject());
        var broken = new UiMetadataStore(path, sqliteDatabase: db);
        if (sqlite) broken.SqliteForTests!.BeforeCommitForTests = () => throw new IOException("failed");
        else broken.WriteFile = (_, _) => throw new IOException("failed");
        Assert.ThrowsExactly<IOException>(() => broken.Delete("a", "same", out _));
        Assert.IsNotNull(broken.Get("draft")["gorynych/group"]);
        Assert.AreEqual(2, broken.List("a").Count);
        var affected = s.Delete("a", "same", out var changed);
        Assert.IsTrue(changed);
        CollectionAssert.AreEqual(new[] { "draft" }, affected);
        var reopened = new UiMetadataStore(path, sqliteDatabase: db);
        Assert.AreEqual(1, reopened.List("a").Count);
        Assert.AreEqual(1, reopened.List("b").Count);
        Assert.IsNull(reopened.Get("draft")["gorynych/group"]);
        Assert.IsNotNull(reopened.Get("archived")["gorynych/group"]);
        Assert.IsNull(reopened.Get("draft")["nested"]!["a"]);
        Assert.AreEqual(2, (int)reopened.Get("draft")["nested"]!["b"]!);
        Assert.AreEqual(2, reopened.Get("draft")["nested"]!["c"]!.AsArray().Count);
    }

    [TestMethod]
    public void Migration_PreservesLegacyFileAndInstancesAndIsIdempotent()
    {
        var path = Path.Combine(TestDirs.New(), "ui.json");
        var first = Guid.NewGuid().ToString("N"); var second = Guid.NewGuid().ToString("N");
        var old = new JsonObject {
            ["projects"] = JsonNode.Parse("""{"a":{"same":"Alpha","unique":"Zulu"},"b":{"same":"Beta"}}"""),
            ["groupInstances"] = new JsonObject { ["a"] = new JsonObject { ["same"] = first }, ["b"] = new JsonObject { ["same"] = second } },
            ["sessions"] = JsonNode.Parse("""{"draft":{"gorynych/group":{"projectKey":"a","groupId":"same"}},"archived":{"gorynych/group":{"projectKey":"b","groupId":"same"}}}""")
        }.ToJsonString();
        File.WriteAllText(path, old);
        var store = new UiMetadataStore(path);
        var a = store.ResolveLegacyGroup("a", "same")!; var b = store.ResolveLegacyGroup("b", "same")!;
        Assert.AreEqual("same", a); Assert.AreNotEqual(a, b);
        Assert.AreEqual(first, store.EnsureGroupInstance("a", "same")); Assert.AreEqual(second, store.EnsureGroupInstance("b", "same"));
        Assert.AreEqual(a, (string?)store.Get("draft")["gorynych/group"]!["groupId"]);
        Assert.AreEqual(b, (string?)store.Get("archived")["gorynych/group"]!["groupId"]);
        Assert.AreEqual(1, store.Get("archived")["gorynych/group"]!.AsObject().Count);
        Assert.AreEqual(old, File.ReadAllText(path));
        var persisted = File.ReadAllText(path + ".v2");
        File.WriteAllText(path, """{"projects":{"later":{"x":"Changed after downgrade"}},"sessions":{}}""");
        var reopened = new UiMetadataStore(path); Assert.AreEqual(persisted, File.ReadAllText(path + ".v2"));
        Assert.IsNull(reopened.ResolveLegacyGroup("later", "x"));
        Assert.AreEqual(b, reopened.ResolveLegacyGroup("b", "same"));
        CollectionAssert.AreEqual(new[] { "Alpha", "Beta", "Zulu" }, reopened.List("").Select(x => (string)x!["name"]!).ToArray());
        var beforeMove = File.ReadAllText(path + ".v2");
        var broken = new UiMetadataStore(path) { WriteFile = (_, _) => throw new IOException("injected") };
        Assert.ThrowsExactly<IOException>(() => broken.Move(b, "up"));
        Assert.AreEqual(beforeMove, File.ReadAllText(path + ".v2"));
        Assert.AreEqual("Alpha", (string?)broken.List("")[0]!["name"]);
        Assert.IsTrue(reopened.Move(b, "up")); Assert.IsFalse(reopened.Move(b, "up"));
        Assert.AreEqual(b, (string?)new UiMetadataStore(path).List("")[0]!["groupId"]);
        reopened.Delete("", b, out _); reopened.Set("", b, "New");
        Assert.IsNull(reopened.ResolveLegacyGroup("b", "same"));
    }

    [TestMethod]
    public void Migration_FailedWritePreservesLegacyAndCanRetry()
    {
        var path = Path.Combine(TestDirs.New(), "ui.json");
        var old = """{"projects":{"p":{"g":"Group"}},"sessions":{}}""";
        File.WriteAllText(path, old);
        Assert.ThrowsExactly<IOException>(() => new UiMetadataStore(path, (_, _) => throw new IOException("injected")));
        Assert.AreEqual(old, File.ReadAllText(path)); Assert.IsFalse(File.Exists(path + ".v2"));
        Assert.AreEqual("g", new UiMetadataStore(path).ResolveLegacyGroup("p", "g"));
    }

    [TestMethod]
    public void Migration_NearLegacySizeLimit()
    {
        var path = Path.Combine(TestDirs.New(), "ui.json");
        var sessions = new JsonObject();
        for (int i = 0; i < 64; i++) sessions[i.ToString()] = new JsonObject { ["data"] = new string('x', 65000) };
        var old = new JsonObject { ["projects"] = JsonNode.Parse("""{"p":{"g":"Group"}}"""), ["sessions"] = sessions }.ToJsonString();
        Assert.IsTrue(old.Length < 4 * 1024 * 1024);
        File.WriteAllText(path, old);
        var store = new UiMetadataStore(path);
        Assert.AreEqual("g", store.ResolveLegacyGroup("p", "g"));
        Assert.AreEqual(old, File.ReadAllText(path));
        Assert.IsTrue(File.Exists(path + ".v2"));
    }

    [TestMethod]
    public void Migration_CollisionKeepsNearLimitAttributesEditable()
    {
        var path = Path.Combine(TestDirs.New(), "ui.json");
        var attrs = new JsonObject { ["gorynych/group"] = new JsonObject { ["projectKey"] = "b", ["groupId"] = "x" }, ["data"] = "" };
        attrs["data"] = new string('x', 64 * 1024 - attrs.ToJsonString().Length);
        Assert.AreEqual(64 * 1024, attrs.ToJsonString().Length);
        File.WriteAllText(path, new JsonObject { ["projects"] = JsonNode.Parse("""{"a":{"x":"A"},"b":{"x":"B"}}"""), ["sessions"] = new JsonObject { ["s"] = attrs } }.ToJsonString());
        var store = new UiMetadataStore(path);
        Assert.IsNull(store.MigrationError);
        var mapped = store.ResolveLegacyGroup("b", "x")!;
        Assert.AreNotEqual("x", mapped); Assert.IsTrue(mapped.Length <= 2);
        Assert.IsTrue(store.Get("s").ToJsonString().Length <= 64 * 1024);
        store.Patch("s", new JsonObject());
    }

    [TestMethod]
    public async Task Migration_OversizedCatalogKeepsServiceAvailable()
    {
        var directory = TestDirs.New(); var path = Path.Combine(directory, "ui-metadata.json");
        var groups = new JsonObject();
        for (int i = 0; i < 150000; i++) groups[i.ToString("x")] = "x";
        var old = new JsonObject { ["projects"] = new JsonObject { ["p"] = groups }, ["sessions"] = new JsonObject() }.ToJsonString();
        Assert.IsTrue(old.Length < 4 * 1024 * 1024);
        File.WriteAllText(path, old);
        var agent = new LifecycleAgent("kimi", canDelete: true);
        await using var conductor = new Conductor(new ConductorOptions { DataDirectory = directory, ServiceId = "t", PeerServerCommand = ["svc", "peers"] }, [agent.Adapter]);
        Assert.IsNotNull(conductor.UiMetadata.MigrationError);
        Assert.AreEqual(old, File.ReadAllText(path)); Assert.IsFalse(File.Exists(path + ".v2"));
        await using var client = await TestClient.ConnectAsync(conductor, agent: "kimi", serviceGroups: true);
        var error = await Assert.ThrowsExactlyAsync<JsonRpcException>(() => client.Rpc.SendRequestAsync(GorynychProtocol.MethodGroupsList, new JsonObject()));
        StringAssert.Contains(error.Message, "migration failed");
        var created = await client.Rpc.RequestAsync<NewSessionRequest, NewSessionResponse>(AcpMethods.Agent.SessionNew, new NewSessionRequest { Cwd = Path.GetTempPath(), McpServers = [] });
        Assert.IsFalse(string.IsNullOrEmpty(created.SessionId));
    }

    [TestMethod]
    public async Task Protocol_InitialPatchAndGroupDeletion()
    {
        var agent = new LifecycleAgent("kimi", canDelete: true);
        await using var conductor = new Conductor(new ConductorOptions { DataDirectory = TestDirs.New(), ServiceId = "t", PeerServerCommand = ["svc", "peers"] }, [agent.Adapter]);
        await using var client = await TestClient.ConnectAsync(conductor, agent: "kimi");
        Assert.AreEqual(true, (bool?)client.Initialized!.AgentCapabilities!.Meta!["gorynych/groups"]);
        await client.Rpc.SendRequestAsync("_gorynych/groups/set", new JsonObject { ["projectKey"] = "p", ["groupId"] = "g", ["name"] = "Group" });
        var created = await client.Rpc.RequestAsync<NewSessionRequest, NewSessionResponse>(AcpMethods.Agent.SessionNew, new NewSessionRequest { Cwd = Path.GetTempPath(), McpServers = [], Meta = new JsonObject { ["gorynych/attributes"] = JsonNode.Parse("""{"gorynych/group":{"projectKey":"p","groupId":"g"},"x":1}""") } });
        var id = created.SessionId;
        await client.Rpc.RequestAsync<PromptRequest, PromptResponse>(AcpMethods.Agent.SessionPrompt, new PromptRequest { SessionId = id, Prompt = [new TextContent { Text = "hello" }] });
        var before = conductor.Store.Get(id)!.UpdatedAt;
        var patch = await client.Rpc.SendRequestAsync("_gorynych/session_attributes/patch", new JsonObject { ["sessionId"] = id, ["patch"] = new JsonObject { ["x"] = 2 } });
        Assert.AreEqual(2, (int)patch!["attributes"]!["x"]!);
        Assert.AreEqual(before, conductor.Store.Get(id)!.UpdatedAt);
        await client.Rpc.SendRequestAsync("_gorynych/groups/delete", new JsonObject { ["projectKey"] = "p", ["groupId"] = "g" });
        var result = await client.Rpc.SendRequestAsync("_gorynych/session_attributes/get", new JsonObject { ["sessionId"] = id });
        Assert.IsNull(result!["attributes"]!["gorynych/group"]);
        Assert.AreEqual(2, (int)result["attributes"]!["x"]!);
        var cleared = await client.Rpc.SendRequestAsync("_gorynych/session_attributes/patch", new JsonObject { ["sessionId"] = id, ["patch"] = new JsonObject { ["x"] = null } });
        Assert.AreEqual(0, cleared!["attributes"]!.AsObject().Count);
        for (int i = 0; i < 100 && !client.Snapshot().Any(u => u["_meta"]?["gorynych/attributes"] is JsonObject attrs && attrs.Count == 0); i++) await Task.Delay(20);
        Assert.IsTrue(client.Snapshot().Any(u => u["_meta"]?["gorynych/attributes"] is JsonObject attrs && attrs.Count == 0));
        var list = await client.Rpc.RequestAsync<ListSessionsRequest, ListSessionsResponse>(AcpMethods.Agent.SessionList, new ListSessionsRequest());
        Assert.AreEqual(0, list.Sessions.Single(s => s.SessionId == id).Meta![GorynychProtocol.MetaAttributes]!.AsObject().Count);
    }

    [TestMethod]
    public async Task Protocol_SharedCatalogFailureAndNoNativeLoad()
    {
        var kimi = new LifecycleAgent("kimi", canDelete: true);
        var claude = new LifecycleAgent("claude", canDelete: false);
        await using var conductor = new Conductor(new ConductorOptions { DataDirectory = TestDirs.New(), ServiceId = "t", PeerServerCommand = ["svc", "peers"] }, [kimi.Adapter, claude.Adapter]);
        await using var a = await TestClient.ConnectAsync(conductor, agent: "kimi", serviceGroups: true);
        await using var b = await TestClient.ConnectAsync(conductor, agent: "claude", serviceGroups: true);
        await a.Rpc.SendRequestAsync("_gorynych/groups/set", new JsonObject { ["projectKey"] = "p", ["groupId"] = "g", ["name"] = "Group" });
        var shared = await b.Rpc.SendRequestAsync("_gorynych/groups/list", new JsonObject { ["projectKey"] = "p" });
        Assert.AreEqual(1, shared!["groups"]!.AsArray().Count);
        for (int i = 0; i < 100 && (!a.Notices.Contains("_gorynych/groups_changed") || !b.Notices.Contains("_gorynych/groups_changed")); i++) await Task.Delay(20);
        CollectionAssert.Contains(a.Notices, "_gorynych/groups_changed");
        CollectionAssert.Contains(b.Notices, "_gorynych/groups_changed");
        var created = await a.Rpc.RequestAsync<NewSessionRequest, NewSessionResponse>(AcpMethods.Agent.SessionNew, new NewSessionRequest { Cwd = Path.GetTempPath(), McpServers = [] });
        var id = created.SessionId;
        var calls = kimi.CallsFor(id);
        await a.Rpc.SendRequestAsync("_gorynych/session_attributes/patch", new JsonObject { ["sessionId"] = id, ["patch"] = new JsonObject { ["x"] = 1 } });
        CollectionAssert.AreEqual(calls, kimi.CallsFor(id));
        for (int i = 0; i < 100 && !a.Snapshot().Any(u => (int?)u["_meta"]?[GorynychProtocol.MetaAttributes]?["x"] == 1); i++) await Task.Delay(20);
        var updatesBefore = a.Snapshot().Length;
        var changesBefore = a.ChangeLog().Length;
        int noticesBefore; lock (a.Notices) noticesBefore = a.Notices.Count;
        conductor.UiMetadata.WriteFile = (_, _) => throw new IOException("injected");
        await Assert.ThrowsExactlyAsync<JsonRpcException>(() => a.Rpc.SendRequestAsync("_gorynych/session_attributes/patch", new JsonObject { ["sessionId"] = id, ["patch"] = new JsonObject { ["x"] = 2 } }));
        var result = await a.Rpc.SendRequestAsync("_gorynych/session_attributes/get", new JsonObject { ["sessionId"] = id });
        Assert.AreEqual(1, (int)result!["attributes"]!["x"]!);
        Assert.AreEqual(updatesBefore, a.Snapshot().Length);
        Assert.AreEqual(changesBefore, a.ChangeLog().Length);
        lock (a.Notices) Assert.AreEqual(noticesBefore, a.Notices.Count);
        conductor.UiMetadata.WriteFile = (_, _) => throw new UnauthorizedAccessException("injected");
        await a.Rpc.SendRequestAsync(AcpMethods.Agent.SessionDelete, new JsonObject { ["sessionId"] = id });
        Assert.IsNull(conductor.Store.Get(id));
    }

    [TestMethod]
    public async Task Protocol_RestartRetainsArchivedAttributes()
    {
        var directory = TestDirs.New();
        var agent = new LifecycleAgent("kimi", canDelete: true);
        Conductor Create() => new(new ConductorOptions { DataDirectory = directory, ServiceId = "t", PeerServerCommand = ["svc", "peers"] }, [agent.Adapter]);
        string id;
        await using (var first = Create())
        await using (var client = await TestClient.ConnectAsync(first, agent: "kimi"))
        {
            await client.Rpc.SendRequestAsync(GorynychProtocol.MethodGroupsSet, new JsonObject { ["projectKey"] = "p", ["groupId"] = "empty", ["name"] = "Empty" });
            await client.Rpc.SendRequestAsync(GorynychProtocol.MethodGroupsSet, new JsonObject { ["projectKey"] = "p", ["groupId"] = "occupied", ["name"] = "Occupied" });
            id = (await client.Rpc.RequestAsync<NewSessionRequest, NewSessionResponse>(AcpMethods.Agent.SessionNew, new NewSessionRequest { Cwd = Path.GetTempPath(), McpServers = [] })).SessionId;
            await client.Rpc.RequestAsync<PromptRequest, PromptResponse>(AcpMethods.Agent.SessionPrompt, new PromptRequest { SessionId = id, Prompt = [new TextContent { Text = "hello" }] });
            await client.Rpc.SendRequestAsync("_gorynych/session_attributes/patch", new JsonObject { ["sessionId"] = id, ["patch"] = new JsonObject { ["label"] = "kept", [GorynychProtocol.MetaGroup] = new JsonObject { ["projectKey"] = "p", ["groupId"] = "occupied" } } });
            await client.Rpc.SendRequestAsync(GorynychProtocol.MethodArchive, new JsonObject { ["sessionId"] = id, ["archived"] = true });
        }
        await using (var second = Create())
        await using (var client = await TestClient.ConnectAsync(second, agent: "kimi"))
        {
            Assert.IsTrue(second.Store.Get(id)!.Archived);
            var result = await client.Rpc.SendRequestAsync("_gorynych/session_attributes/get", new JsonObject { ["sessionId"] = id });
            Assert.AreEqual("kept", (string?)result!["attributes"]!["label"]);
            var groups = await client.Rpc.SendRequestAsync("_gorynych/groups/list", new JsonObject { ["projectKey"] = "p" });
            Assert.AreEqual(2, groups!["groups"]!.AsArray().Count);
            var list = await client.Rpc.RequestAsync<ListSessionsRequest, ListSessionsResponse>(AcpMethods.Agent.SessionList, new ListSessionsRequest { Meta = new JsonObject { [GorynychProtocol.MetaIncludeArchived] = true } });
            Assert.AreEqual("occupied", (string?)list.Sessions.Single(s => s.SessionId == id).Meta![GorynychProtocol.MetaAttributes]![GorynychProtocol.MetaGroup]!["groupId"]);
            await client.Rpc.SendRequestAsync(GorynychProtocol.MethodArchive, new JsonObject { ["sessionId"] = id, ["archived"] = false });
            result = await client.Rpc.SendRequestAsync(GorynychProtocol.MethodAttributesGet, new JsonObject { ["sessionId"] = id });
            Assert.AreEqual("occupied", (string?)result!["attributes"]![GorynychProtocol.MetaGroup]!["groupId"]);
            await client.Rpc.SendRequestAsync(GorynychProtocol.MethodArchive, new JsonObject { ["sessionId"] = id, ["archived"] = true });
            var draft = await client.Rpc.RequestAsync<NewSessionRequest, NewSessionResponse>(AcpMethods.Agent.SessionNew, new NewSessionRequest { Cwd = Path.GetTempPath(), McpServers = [], Meta = new JsonObject { [GorynychProtocol.MetaAttributes] = new JsonObject { [GorynychProtocol.MetaGroup] = new JsonObject { ["projectKey"] = "p", ["groupId"] = "occupied" }, ["draft"] = true } } });
            await client.Rpc.SendRequestAsync(GorynychProtocol.MethodGroupsDelete, new JsonObject { ["projectKey"] = "p", ["groupId"] = "occupied" });
            result = await client.Rpc.SendRequestAsync(GorynychProtocol.MethodAttributesGet, new JsonObject { ["sessionId"] = id });
            Assert.IsNull(result!["attributes"]![GorynychProtocol.MetaGroup]);
            Assert.AreEqual("kept", (string?)result["attributes"]!["label"]);
            var draftAttributes = await client.Rpc.SendRequestAsync(GorynychProtocol.MethodAttributesGet, new JsonObject { ["sessionId"] = draft.SessionId });
            Assert.IsNull(draftAttributes!["attributes"]![GorynychProtocol.MetaGroup]);
            Assert.AreEqual(true, (bool?)draftAttributes["attributes"]!["draft"]);
            await client.Rpc.SendRequestAsync(GorynychProtocol.MethodArchive, new JsonObject { ["sessionId"] = id, ["archived"] = false });
            result = await client.Rpc.SendRequestAsync(GorynychProtocol.MethodAttributesGet, new JsonObject { ["sessionId"] = id });
            Assert.IsNull(result!["attributes"]![GorynychProtocol.MetaGroup]);
            Assert.AreEqual("kept", (string?)result["attributes"]!["label"]);
        }
    }
}
