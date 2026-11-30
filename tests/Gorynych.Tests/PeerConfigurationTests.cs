using Gorynych.Service;

namespace Gorynych.Tests;

[TestClass]
public sealed class PeerConfigurationTests
{
    [TestMethod]
    public void RoundTripPreservesArgumentsAndEnvironment()
    {
        var path = PeerConfiguration.PathIn(TestDirs.New());
        var expected = new PeerEntry("R-PC-167", "ssh", ["-T", "work", "Gorynych.Service.exe peer"],
            [new("KEY", ""), new("OTHER", "value")]);
        PeerConfiguration.Write(path, [expected]);
        var actual = PeerConfiguration.Read(path);
        Assert.AreEqual(1, actual.Count);
        Assert.IsTrue(expected.SameLaunch(actual[0]));
    }

    [TestMethod]
    public void RejectsDuplicateNamesAndMalformedEnvironment()
    {
        var path = PeerConfiguration.PathIn(TestDirs.New());
        File.WriteAllText(path, "[{\"name\":\"work\",\"command\":\"ssh\",\"args\":[],\"env\":[]},{\"name\":\"WORK\",\"command\":\"ssh\",\"args\":[],\"env\":[]}]");
        Assert.ThrowsExactly<FormatException>(() => PeerConfiguration.Read(path));
        File.WriteAllText(path, "[{\"name\":\"work\",\"command\":\"ssh\",\"args\":[],\"env\":[{\"name\":\"a=b\",\"value\":\"x\"}]}]");
        Assert.ThrowsExactly<FormatException>(() => PeerConfiguration.Read(path));
    }
}
