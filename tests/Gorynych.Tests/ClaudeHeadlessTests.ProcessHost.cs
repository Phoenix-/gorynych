using System.Diagnostics;
using System.IO.Pipes;
using Gorynych.Service;
using Gorynych.Service.Hosts;

namespace Gorynych.Tests;

public sealed partial class ClaudeHeadlessTests
{
    sealed class CompletionProcessHost(string cwd, string ledger, string fake, bool native = false, bool peer = false) : IHostLauncher, IAsyncDisposable
    {
        readonly string pipe = "gorynych-completion-" + Guid.NewGuid().ToString("N");
        readonly CancellationTokenSource stop = new();
        Process? process; Task? server; NamedPipeServerStream? activeConnection;
        public Conductor? Service { get; set; }
        public int Pid => process?.Id ?? 0;
        public void BreakConnection() => Volatile.Read(ref activeConnection)?.Dispose();
        public bool IsAlive(string adapter, string slot) => process is { HasExited: false };
        public void Launch(string adapter, string slot)
        {
            if (process is not null) throw new InvalidOperationException("test launches only one host");
            server = Serve();
            process = ReportHostProbe.Start(peer ? "peer-host" : native ? "completion-host-native" : "completion-host", pipe, cwd, fake, ledger, slot);
        }
        async Task Serve()
        {
            while (!stop.IsCancellationRequested)
            {
                await using var connection = new NamedPipeServerStream(pipe, PipeDirection.InOut, NamedPipeServerStream.MaxAllowedServerInstances,
                    PipeTransmissionMode.Byte, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
                try
                {
                    await connection.WaitForConnectionAsync(stop.Token);
                    Volatile.Write(ref activeConnection, connection);
                    if (Service is { } service)
                    {
                        await service.ServeHostAsync(connection, connection, "completion-process-host");
                        // Running excludes stale generations; keep the accepted pipe alive
                        // for either a current or an admitted stale host.
                        if (service.Agents["claude"].Links.LastOrDefault() is { } link)
                            await link.Rpc.Completion.WaitAsync(stop.Token);
                    }
                }
                catch (OperationCanceledException) when (stop.IsCancellationRequested) { return; }
                catch (IOException) when (!stop.IsCancellationRequested) { }
                catch (ObjectDisposedException) when (!stop.IsCancellationRequested) { }
                finally { Interlocked.CompareExchange(ref activeConnection, null, connection); }
            }
        }
        public async Task CloseNativeGracefully()
        {
            if (process is null) return;
            Assert.AreEqual("HOST_STARTED", await process.StandardOutput.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(15)));
            await process.StandardInput.WriteLineAsync("CLOSE_NATIVE"); await process.StandardInput.FlushAsync();
            Assert.AreEqual("NATIVE_EXITED", await process.StandardOutput.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(25)), "no forced cleanup");
            if (!peer) return;
            if (process.HasExited) { Assert.AreEqual(0, process.ExitCode); return; }
            try
            {
                await process.StandardInput.WriteLineAsync("STOP_HOST"); await process.StandardInput.FlushAsync();
                Assert.AreEqual("HOST_STOPPING", await process.StandardOutput.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(15)));
            }
            catch (IOException) when (process.HasExited && process.ExitCode == 0) { }
            await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(15)); Assert.AreEqual(0, process.ExitCode);
        }
        public async Task WaitExited() { if (process is not null) { await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(15)); Assert.AreEqual(0, process.ExitCode); } }
        public async ValueTask DisposeAsync()
        {
            stop.Cancel();
            if (server is not null) try { await server.WaitAsync(TimeSpan.FromSeconds(15)); } catch (OperationCanceledException) { }
            if (process is not null) { await WaitExited(); process.Dispose(); }
            stop.Dispose();
        }
    }

}
