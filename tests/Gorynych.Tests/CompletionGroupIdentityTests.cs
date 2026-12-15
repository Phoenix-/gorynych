using Gorynych.Service;
using Gorynych.Acp;
using Gorynych.Acp.Hosting;
using System.Text.Json.Nodes;

namespace Gorynych.Tests;

[TestClass]
public sealed class CompletionGroupIdentityTests
{
    [TestMethod]
    public void GroupInstanceSurvivesRenameAndRestartButNotDeletionAndReuse()
    {
        var path = Path.Combine(TestDirs.New(), "metadata.json"); var store = new UiMetadataStore(TestDirs.StoragePath(path));
        Assert.IsNull(store.EnsureGroupInstance("project", "group"));
        store.Set("project", "group", "First");
        var original = store.EnsureGroupInstance("project", "group"); Assert.IsNotNull(original);
        Assert.AreEqual(original, (string?)store.List("project")[0]!["instanceId"]);
        store.Set("project", "group", "Renamed");
        Assert.AreEqual(original, new UiMetadataStore(TestDirs.StoragePath(path)).EnsureGroupInstance("project", "group"));
        store.Delete("project", "group", out var deleted); Assert.IsTrue(deleted);
        store.Set("project", "group", "Recreated");
        var replacement = new UiMetadataStore(TestDirs.StoragePath(path)).EnsureGroupInstance("project", "group");
        Assert.IsNotNull(replacement); Assert.AreNotEqual(original, replacement);
    }

    [TestMethod]
    public void FailedInstanceOrDeleteCommitDoesNotChangeBinding()
    {
        var path = Path.Combine(TestDirs.New(), "metadata.json"); var store = new UiMetadataStore(TestDirs.StoragePath(path));
        store.Set("project", "group", "First"); var original = store.EnsureGroupInstance("project", "group");
        store.SqliteForTests.BeforeCommitForTests = () => throw new IOException("injected");
        Assert.ThrowsExactly<IOException>(() => store.Delete("project", "group", out _));
        Assert.AreEqual(original, store.EnsureGroupInstance("project", "group"));
        Assert.AreEqual(original, new UiMetadataStore(TestDirs.StoragePath(path)).EnsureGroupInstance("project", "group"));
    }

}
