using System.Text.Json.Nodes;
using Gorynych.Service;
using Gorynych.Service.Hosts;

namespace Gorynych.Tests;

[TestClass]
public sealed class NativeVerifiedRouteTests
{
    static readonly NativeScope Scope = new("adapter", "root");

    static NativeIngress Stream()
    {
        var stream = new NativeIngress(64, 65536);
        stream.Created(Scope.Root, stream.BeforeNew());
        stream.Append(new(Scope.Root, null, JsonNode.Parse(
            """{"sessionUpdate":"state_update","state":"idle","background":[]}""")!.AsObject()));
        return stream;
    }

    static NativeIngress.HostCut Cut(NativeIngress stream)
    {
        var response = NativeHostRead.Reply(stream, Scope.Root, new() { ["capture"] = true });
        return NativeHostRead.DecodeBase(response, new(stream.ConnectionId, Scope.Root, 0))!;
    }

    static NativeRouteChange Change(SqliteNativeIngressStore store, Guid? before, Guid? connection)
    {
        var change = new NativeRouteChange(Scope, before, connection);
        Assert.AreEqual(NativeCommitResult.Committed, store.ChangeRoute(change));
        return change;
    }

    [TestMethod]
    public void SameConnectionRotationRevocationAndReplacementFenceOldReader()
    {
        var path = Path.Combine(TestDirs.New(), "native.db");
        var reader = new SqliteNativeIngressStore(path);
        var owner = new SqliteNativeIngressStore(path);
        var stream = Stream();
        var cut = Cut(stream);
        var first = Change(owner, null, stream.ConnectionId);
        Assert.AreEqual(NativeCommitResult.Committed, owner.InstallBase(Scope, first.Token, null, cut, "a"));
        Assert.IsNull(reader.ReadVerifiedView(Scope, Guid.Empty));
        Assert.IsNull(reader.ReadVerifiedView(Scope, Guid.NewGuid()));
        var snapshot = reader.ReadVerifiedView(Scope, first.Token);
        Assert.IsNotNull(snapshot);
        var second = Change(owner, first.Token, stream.ConnectionId);
        Assert.IsNull(reader.ReadVerifiedView(Scope, first.Token));
        Assert.IsTrue(reader.ReadVerifiedView(Scope, second.Token)!.CoversPublication(cut.End));

        var revoked = Change(owner, second.Token, null);
        Assert.IsNull(reader.ReadVerifiedView(Scope, second.Token));
        Assert.IsNull(reader.ReadVerifiedView(Scope, revoked.Token));
        Assert.IsNotNull(reader.ReadVerifiedView(Scope));
        var replacement = Stream();
        var third = Change(owner, revoked.Token, replacement.ConnectionId);
        Assert.IsNull(reader.ReadVerifiedView(Scope, third.Token));
        var fresh = Cut(replacement);
        Assert.AreEqual(NativeCommitResult.Committed, owner.InstallBase(Scope, third.Token, cut.End, fresh, "b"));
        Assert.AreEqual(fresh.End, reader.ReadVerifiedView(Scope, third.Token)!.Checkpoint);
        Assert.IsNull(reader.ReadVerifiedView(Scope, first.Token));
        // A returned view is immutable evidence of a past read, never a lease.
        Assert.AreEqual(cut.End, snapshot.Checkpoint);
        Assert.IsFalse(snapshot.CoversPublication(fresh.End));
    }

    [TestMethod]
    public async Task ReaderCannotCombinePredecessorTokenWithSuccessorCheckpoint()
    {
        var path = Path.Combine(TestDirs.New(), "native.db");
        var reader = new SqliteNativeIngressStore(path);
        var writer = new SqliteNativeIngressStore(path);
        var stream = Stream();
        var cut = Cut(stream);
        var current = Change(writer, null, stream.ConnectionId);
        Assert.AreEqual(NativeCommitResult.Committed, writer.InstallBase(Scope, current.Token, null, cut, "host"));
        for (int i = 0; i < 12; ++i)
        {
            var prior = current.Token;
            var oldEnd = cut.End;
            stream.Append(new("other", null, new JsonObject { ["sessionUpdate"] = "other" }));
            cut = Cut(stream);
            using var start = new ManualResetEventSlim();
            var racing = Task.Run(() =>
            {
                start.Wait();
                return reader.ReadVerifiedView(Scope, prior);
            });
            start.Set();
            current = Change(writer, prior, stream.ConnectionId);
            Assert.AreEqual(NativeCommitResult.Committed, writer.InstallBase(Scope, current.Token, oldEnd, cut, "host"));
            var view = await racing;
            if (view != null) Assert.AreEqual(oldEnd, view.Checkpoint);
            Assert.IsNull(reader.ReadVerifiedView(Scope, prior));
            Assert.AreEqual(cut.End, reader.ReadVerifiedView(Scope, current.Token)!.Checkpoint);
        }
    }
}
