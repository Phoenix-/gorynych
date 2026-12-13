using Gorynych.Acp.Hosting;
using Gorynych.Service;

namespace Gorynych.Tests;

[TestClass]
public sealed class SessionStoreNoopTests
{
    [TestMethod]
    public void UnchangedUpdateIsNotWritten()
    {
        var path = Path.Combine(TestDirs.New(), "sessions.json");
        var writes = 0;
        var store = new SessionStore(path) { WriteFile = (p, json, retry) => { writes++; AtomicFile.WriteAllText(p, json, retry: retry); } };
        store.Update("s1", "kimi", r => { r.Cwd = "w"; r.Title = "t"; });
        Assert.AreEqual(1, writes);
        store.Update("s1", "kimi", r => { r.Cwd = "w"; r.Title = "t"; });
        Assert.AreEqual(1, writes, "a refresh that changes nothing is not written");
        store.Update("s1", "kimi", r => r.Title = "u");
        Assert.AreEqual(2, writes, "a real change is written");
        store.Update("s1", "kimi", r => { }, durable: true);
        Assert.AreEqual(3, writes, "a durable update still writes");
        Assert.AreEqual("u", new SessionStore(path).Get("s1")!.Title);
    }
}
