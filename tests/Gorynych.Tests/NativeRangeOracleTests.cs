using System.Text.Json.Nodes;
using Gorynych.Service;

namespace Gorynych.Tests;

[TestClass]
public sealed class NativeRangeOracleTests
{
    [TestMethod]
    public void EmptyAdvancesAndIndependentRouteEvidenceWithoutBase()
    {
        var path = Path.Combine(TestDirs.New(), "capture.db");
        var scope = new NativeScope("test", "root");
        var connection = Guid.NewGuid();
        NativeIngress.Cursor At(long position) => new(connection, scope.Root, position);
        var store = new SqliteNativeIngressStore(path);
        var interval = Guid.NewGuid();
        NativeSessionUpdate Child() => new("worker", scope.Root, new JsonObject
        {
            ["sessionUpdate"] = "tool_call_update", ["toolCallId"] = "tool", ["rawOutput"] = null
        }) { History = true, ForegroundInterval = interval };
        NativeRangeOracle.Range[] expected = [new(0, 3, []), new(3, 5, [Child()]), new(5, 6, [])];
        string? Check(params NativeRangeOracle.Range[] ranges) =>
            NativeRangeOracle.Check(path, scope, null, At(6), ranges);
        Assert.AreEqual(NativeCommitResult.Committed, store.TryCommit(scope, null, new(At(3), false, []), "host"));
        Assert.IsNull(NativeRangeOracle.Check(path, scope, null, At(3), [expected[0]]));
        Assert.IsNotNull(Check(expected));
        Assert.AreEqual(NativeCommitResult.Committed, store.TryCommit(scope, At(3), new(At(5), false, [Child()]), "host"));
        Assert.AreEqual(NativeCommitResult.Committed, store.TryCommit(scope, At(5), new(At(6), false, []), "host"));
        Assert.IsNull(Check(expected));
        Assert.IsNotNull(Check(expected[1], expected[2]));
        Assert.IsNotNull(Check(expected[0], expected[1]));
        Assert.IsNotNull(Check(expected[0], new(2, 5, [Child()]), expected[2]));
        Assert.IsNotNull(Check(new NativeRangeOracle.Range(0, 6, [])));
        Assert.IsNotNull(NativeRangeOracle.Check(path, scope, At(0), At(6), expected));
        Assert.IsNotNull(NativeRangeOracle.Check(path, scope, null, At(6) with { Connection = Guid.NewGuid() }, expected));
        var absent = Child();
        absent.Update.Remove("rawOutput");
        Assert.IsNotNull(Check(expected[0], new(3, 5, [absent]), expected[2]));
        Assert.IsNotNull(Check(expected[0], new(3, 5, [Child() with { History = false }]), expected[2]));
        Assert.IsNotNull(Check(expected[0], new(3, 5, [Child() with { ForegroundInterval = Guid.NewGuid() }]), expected[2]));
        Assert.IsNull(Check(expected));
    }
}
