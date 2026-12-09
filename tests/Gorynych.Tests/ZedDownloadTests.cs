using System.IO.Compression;
using System.Net;
using System.Security.Cryptography;
using System.Text.Json.Nodes;
using Gorynych.Service;

namespace Gorynych.Tests;

[TestClass]
public sealed class ZedDownloadTests
{
    static byte[] Archive(string name)
    {
        using var buffer = new MemoryStream();
        using (var zip = new ZipArchive(buffer, ZipArchiveMode.Create, leaveOpen: true))
        using (var writer = new StreamWriter(zip.CreateEntry(name).Open())) writer.Write("fake executable");
        return buffer.ToArray();
    }

    sealed class Handler(byte[] zip, bool corrupt = false) : HttpMessageHandler
    {
        public int Calls;
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Calls++;
            if (request.RequestUri!.ToString() == ZedDownload.ReleaseUrl)
            {
                var digest = corrupt ? new string('0', 64) : Convert.ToHexString(SHA256.HashData(zip)).ToLowerInvariant();
                var json = new JsonObject { ["assets"] = new JsonArray(new JsonObject { ["name"] = ZedDownload.Asset, ["digest"] = "sha256:" + digest, ["size"] = zip.Length }) };
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(json.ToJsonString()) });
            }
            Assert.AreEqual(ZedDownload.AssetUrl, request.RequestUri.ToString());
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(zip) });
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
    sealed class HangingHandler(bool metadata, byte[] zip) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            if ((request.RequestUri!.ToString() == ZedDownload.ReleaseUrl) == metadata)
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StreamContent(new HangingStream()) });
            var digest = Convert.ToHexString(SHA256.HashData(zip)).ToLowerInvariant();
            var json = new JsonObject { ["assets"] = new JsonArray(new JsonObject { ["name"] = ZedDownload.Asset, ["digest"] = "sha256:" + digest, ["size"] = zip.Length }) };
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(json.ToJsonString()) });
        }
    }

    [TestMethod]
    [DataRow(true)]
    [DataRow(false)]
    public async Task HangingResponseBodyTimesOutAndCleansUp(bool metadata)
    {
        var target = Path.Combine(TestDirs.New(), "zed");
        using var http = new HttpClient(new HangingHandler(metadata, Archive("zed.exe")));
        var error = await ZedDownload.InstallAsync(http, target, CancellationToken.None, TimeSpan.FromMilliseconds(100));
        StringAssert.Contains(error!, "timed out"); Assert.IsFalse(Directory.Exists(target));
    }

    [TestMethod]
    public async Task VerifiedNestedArchiveInstallsWithoutOverwriting()
    {
        var target = Path.Combine(TestDirs.New(), "Zed Gorynych");
        var handler = new Handler(Archive("zed-gorynych/zed.exe")); using var http = new HttpClient(handler);
        Assert.IsNull(await ZedDownload.InstallAsync(http, target, CancellationToken.None));
        Assert.AreEqual("fake executable", File.ReadAllText(Path.Combine(target, "zed.exe")));
        Assert.IsNotNull(await ZedDownload.InstallAsync(http, target, CancellationToken.None));
        Assert.AreEqual(2, handler.Calls, "existing destination is checked before any download");
    }

    [TestMethod]
    public async Task RejectsWrongDigestAndTraversal()
    {
        var parent = TestDirs.New(); var first = Path.Combine(parent, "first"); var second = Path.Combine(parent, "second");
        using (var http = new HttpClient(new Handler(Archive("zed.exe"), corrupt: true)))
            StringAssert.Contains((await ZedDownload.InstallAsync(http, first, CancellationToken.None))!, "SHA-256");
        Assert.IsFalse(Directory.Exists(first));
        using (var http = new HttpClient(new Handler(Archive("../escape.exe"))))
            StringAssert.Contains((await ZedDownload.InstallAsync(http, second, CancellationToken.None))!, "unsafe");
        Assert.IsFalse(Directory.Exists(second)); Assert.IsFalse(File.Exists(Path.Combine(parent, "escape.exe")));
    }
}
