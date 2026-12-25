namespace Gorynych.Service;

public sealed partial class AgentHost
{
    // One attempt per local route lifetime. A terminal result must not turn
    // into an implicit retry on the next scan, even on the same connection.
    Dictionary<string, object>? captureAttempts;

    internal (string Root, object Attempt)? TakeCapture()
    {
        lock (linksGate)
        {
            if (closing || closed) return null;
            foreach (var (root, link) in route)
            {
                if (link.NativeConnectionId is null || link.Rpc.IsClosed ||
                    captureAttempts?.ContainsKey(root) == true) continue;
                var attempt = new object();
                (captureAttempts ??= []).Add(root, attempt);
                return (root, attempt);
            }
            return null;
        }
    }
}

public sealed partial class Conductor
{
    readonly Task? nativeCapture;

    async Task CaptureNativeAsync(string directory, CancellationToken ct)
    {
        const int maxReaders = 16;
        var readers = new List<Task>();
        SqliteNativeIngressStore? db = null;
        try
        {
            ServiceLog.Info("native capture enabled, waiting for hosted upstream v2 routes");
            while (!ct.IsCancellationRequested)
            {
                readers.RemoveAll(task => task.IsCompleted);
                foreach (var host in agents.Values)
                {
                    if (readers.Count == maxReaders || ct.IsCancellationRequested) break;
                    if (host.TakeCapture() is not { } candidate) continue;
                    db ??= new SqliteNativeIngressStore(Path.Combine(directory, "native-capture.db"));
                    readers.Add(CaptureRouteAsync(host, candidate.Root, candidate.Attempt, db, ct));
                }
                await Task.Delay(TimeSpan.FromSeconds(1), ct);
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        catch (Exception e) { ServiceLog.Warn($"native capture discovery stopped ({e.GetType().Name})"); }
        finally { await Task.WhenAll(readers); }
    }

    static async Task CaptureRouteAsync(AgentHost host, string root, object attempt,
        SqliteNativeIngressStore db, CancellationToken ct)
    {
        var scope = new NativeScope(host.Name, root);
        var label = $"native capture {host.Name} {SessionJournal.FileNameFor(root)}";
        try
        {
            var prior = db.ReadRoute(scope);
            await using var writer = await AgentHost.NativeWriter.OpenAsync(host, root, db, prior?.Token, ct,
                captureAttempt: attempt);
            if (writer is null)
            {
                ServiceLog.Warn($"{label} registration unavailable");
                return;
            }
            ServiceLog.Info($"{label} started");
            var result = await writer.RunAsync(TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(10), ct, idleLimit: TimeSpan.FromSeconds(5));
            ServiceLog.Info($"{label} stopped ({result})");
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        catch (Exception e) { ServiceLog.Warn($"{label} failed ({e.GetType().Name})"); }
    }
}
