using System.Net;
using System.Security.Cryptography;
using System.Text.Json.Nodes;
using Gorynych.Service;

namespace Gorynych.Tests;

[TestClass]
public sealed class ZedDownloadTests
{
    const string Name = "zed-gorynych-setup-100-2.exe";
    static JsonObject Asset(string name, byte[] bytes, string? digest = null) => new()
    {
        ["name"] = name, ["state"] = "uploaded", ["size"] = (long)bytes.Length,
        ["digest"] = "sha256:" + (digest ?? Convert.ToHexString(SHA256.HashData(bytes)))
    };
    sealed class Handler(byte[] bytes, bool corrupt = false) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            if (request.RequestUri!.ToString() == ZedDownload.ReleaseUrl)
            {
                var json = new JsonObject { ["assets"] = new JsonArray(Asset("zed-gorynych-setup-99-9.exe", bytes), Asset(Name, bytes, corrupt ? new string('0', 64) : null)) };
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(json.ToJsonString()) });
            }
            Assert.AreEqual(ZedDownload.AssetUrl + Name, request.RequestUri.ToString());
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(bytes) });
        }
    }
    sealed class HangingStream : Stream
    {
        public override bool CanRead => true; public override bool CanSeek => false; public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException(); public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken ct = default) { await Task.Delay(Timeout.Infinite, ct); return 0; }
        public override void Flush() => throw new NotSupportedException(); public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException(); public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
    sealed class HangingHandler(bool metadata, byte[] bytes) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            if ((request.RequestUri!.ToString() == ZedDownload.ReleaseUrl) == metadata)
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StreamContent(new HangingStream()) });
            var json = new JsonObject { ["assets"] = new JsonArray(Asset(Name, bytes)) };
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(json.ToJsonString()) });
        }
    }
    [TestMethod]
    public void SelectsNewestBuildAndRejectsDuplicateOrInvalidMetadata()
    {
        byte[] bytes = [1, 2];
        var root = new JsonObject { ["assets"] = new JsonArray(Asset("zed-gorynych-setup-9-99.exe", bytes), Asset("zed-gorynych-setup-10-1.exe", bytes), Asset(Name, bytes), Asset("zed-gorynych-setup-100-1.exe", bytes)) };
        Assert.AreEqual(Name, ZedDownload.SelectAsset(root).Name);
        ((JsonArray)root["assets"]!).Add(Asset(Name, bytes));
        Assert.ThrowsExactly<InvalidDataException>(() => ZedDownload.SelectAsset(root));
        ((JsonArray)root["assets"]!).RemoveAt(4);
        root["assets"]![2]!["size"] = 0L;
        Assert.ThrowsExactly<InvalidDataException>(() => ZedDownload.SelectAsset(root));
    }
    [TestMethod]
    [DataRow(true)]
    [DataRow(false)]
    public async Task HangingResponseBodyTimesOut(bool metadata)
    {
        using var http = new HttpClient(new HangingHandler(metadata, [1, 2]));
        var result = await ZedDownload.InstallAsync(http, Path.Combine(TestDirs.New(), "zed"), "shortcut", TextWriter.Null, CancellationToken.None, TimeSpan.FromMilliseconds(100));
        StringAssert.Contains(result.Error!, "timed out");
    }
    [TestMethod]
    public async Task VerificationPrecedesRunAndInstallerResultIsPropagated()
    {
        var target = Path.Combine(TestDirs.New(), "zed"); var output = new StringWriter(); var calls = 0; string? temp = null;
        using (var http = new HttpClient(new Handler([1, 2, 3], true)))
        {
            var result = await ZedDownload.InstallAsync(http, target, "shortcut", output, CancellationToken.None, run: _ => { calls++; return Task.FromResult(0); }, isRunning: () => false);
            StringAssert.Contains(result.Error!, "SHA-256"); Assert.AreEqual(0, calls);
        }
        using (var http = new HttpClient(new Handler([1, 2, 3])))
        {
            var result = await ZedDownload.InstallAsync(http, target, "shortcut", output, CancellationToken.None, run: path => { temp = path; Assert.IsTrue(File.Exists(path)); return Task.FromResult(7); }, isRunning: () => false);
            Assert.AreEqual(7, result.Code); Assert.IsFalse(File.Exists(temp));
        }
        using (var http = new HttpClient(new Handler([1, 2, 3])))
        {
            var result = await ZedDownload.InstallAsync(http, target, "shortcut", output, CancellationToken.None, run: _ => { calls++; return Task.FromResult(0); }, isRunning: () => true);
            StringAssert.Contains(result.Error!, "Close Zed"); Assert.AreEqual(0, calls);
        }
        using (var http = new HttpClient(new Handler([1, 2, 3])))
        {
            var result = await ZedDownload.InstallAsync(http, target, "shortcut", output, CancellationToken.None, run: _ => Task.FromResult(0), isRunning: () => false, exists: _ => true);
            Assert.IsNull(result.Error); StringAssert.Contains(output.ToString(), "3 bytes"); StringAssert.Contains(output.ToString(), "shortcut");
        }
    }
    [TestMethod]
    public void InstallerArgumentsAreExplicit()
    {
        var args = ZedDownload.InstallerStartInfo("setup.exe", @"C:\Some Path").ArgumentList;
        CollectionAssert.AreEqual(new[] { "/SP-", "/SILENT", "/SUPPRESSMSGBOXES", "/NORESTART", @"/DIR=C:\Some Path", "/GROUP=Zed Gorynych" }, args.ToArray());
    }
}
