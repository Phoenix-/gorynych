using System.IO.Pipes;
using System.Text.Json.Nodes;
using Gorynych.Acp;
using Gorynych.Acp.JsonRpc;
using Gorynych.Service;

namespace Gorynych.Tests;

[TestClass]
public sealed class StatusProbeTests
{
    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task EntireExchangeHasDeadline(bool hangOnStatus)
    {
        var pipe = "gorynych-doctor-test-" + Guid.NewGuid().ToString("N");
        await using var server = new NamedPipeServerStream(pipe, PipeDirection.InOut, 1, PipeTransmissionMode.Byte, PipeOptions.Asynchronous);
        var accept = server.WaitForConnectionAsync();
        var probe = StatusCommand.ProbeAsync(pipe, readOnly: true, TimeSpan.FromSeconds(1));
        await accept.WaitAsync(TimeSpan.FromSeconds(5));
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var rpc = new JsonRpcConnection(server, server, "hung-server");
        rpc.RequestHandler = async (request, _) =>
        {
            if (hangOnStatus && request.Method == AcpMethods.Agent.Initialize) return new JsonObject();
            await release.Task;
            return new JsonObject();
        };
        rpc.Start();
        try
        {
            var result = await probe.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.IsNull(result.Status); Assert.IsTrue(result.TimedOut);
        }
        finally { release.TrySetResult(); }
    }

    [TestMethod]
    public async Task OlderServiceIsNotAskedForSideEffectingStatus()
    {
        var pipe = "gorynych-doctor-old-" + Guid.NewGuid().ToString("N");
        await using var server = new NamedPipeServerStream(pipe, PipeDirection.InOut, 1, PipeTransmissionMode.Byte, PipeOptions.Asynchronous);
        var accept = server.WaitForConnectionAsync();
        var probe = StatusCommand.ProbeAsync(pipe, readOnly: true, TimeSpan.FromSeconds(2));
        await accept.WaitAsync(TimeSpan.FromSeconds(5));
        var seen = new System.Collections.Concurrent.ConcurrentQueue<string>();
        await using var rpc = new JsonRpcConnection(server, server, "old-server");
        rpc.RequestHandler = (request, _) =>
        {
            seen.Enqueue(request.Method);
            if (request.Method == AcpMethods.Agent.Initialize) return Task.FromResult<JsonNode?>(new JsonObject());
            throw new JsonRpcException(JsonRpcException.MethodNotFound, "unknown method");
        };
        rpc.Start();
        var result = await probe.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.IsTrue(result.Unsupported); Assert.IsFalse(result.TimedOut);
        CollectionAssert.AreEqual(new[] { AcpMethods.Agent.Initialize, Gorynych.Acp.Hosting.GorynychProtocol.MethodDoctorStatus }, seen.ToArray());
    }
}
