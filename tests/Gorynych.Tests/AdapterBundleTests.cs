using Gorynych.Acp.Hosting;
using Gorynych.Adapters.Upstream;
using Gorynych.Service;

namespace Gorynych.Tests;

[TestClass]
public sealed class AdapterBundleTests
{
    [TestMethod]
    public void ExplicitOverrideWinsAndPrivateNodeGetsAnUnquotedArgument()
    {
        var root = TestDirs.New();
        Assert.IsNull(AdapterBundle.Discover(root));
        Assert.IsNotNull(AdapterBundle.Discover(root, required: true));
        Directory.CreateDirectory(Path.Combine(root, "adapters"));
        var bundle = AdapterBundle.Discover(root)!;
        var custom = Path.Combine(root, "my adapter.cmd");
        Assert.AreEqual(custom, new UpstreamAdapter("claude-acp", custom, root, bundle: bundle).Resolve());
        var path = new UpstreamAdapter("claude-acp", null, root, bundle: bundle).Resolve()!;
        Assert.AreEqual(bundle.Entry("claude-agent-acp"), path);
        var info = UpstreamAdapter.StartInfo(path, root, bundle.Node, version: true);
        Assert.AreEqual(bundle.Node, info.FileName);
        CollectionAssert.AreEqual(new[] { path, "--version" }, info.ArgumentList.ToArray());
    }

    [TestMethod]
    public async Task BrokenBundleDoesNotFallBackToGlobalAdaptersOrNpm()
    {
        var bundle = new AdapterBundle(TestDirs.New());
        Directory.CreateDirectory(Path.GetDirectoryName(bundle.Entry("codex-acp"))!);
        File.WriteAllText(bundle.Entry("codex-acp"), "");
        File.WriteAllText(bundle.Node, "");
        var checks = await DoctorCommand.CheckAsync(name => name switch
        {
            "npm" or "node" or "claude-agent-acp" or "codex-acp" => throw new AssertFailedException(name),
            _ => null,
        }, (name, _, _) => Task.FromResult<string?>(AdapterBundle.Version(name)), bundle: bundle);
        Assert.AreEqual("missing", checks.Single(c => c.Name == "claude-agent-acp").Status);
        Assert.AreEqual("ok", checks.Single(c => c.Name == "node").Status);
        var codex = checks.Single(c => c.Name == "codex-acp");
        Assert.AreEqual("ok", codex.Status);
        Assert.AreEqual(CheckedVersions.BundledCodexAcp, codex.Version);
        Assert.AreEqual(0, SetupPlan.Build([], ["claude-acp", "codex-acp"], bundled: true).Npm.Count);
    }
}
