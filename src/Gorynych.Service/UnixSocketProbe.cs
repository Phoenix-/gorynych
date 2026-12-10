using System.Net.Sockets;

namespace Gorynych.Service;

internal static class UnixSocketProbe
{
    internal enum Result { Vacant, Occupied, TimedOut }

    internal static async Task<Result> CheckAsync(string pipe, TimeSpan timeout, Func<string, CancellationToken, Task>? connect = null)
    {
        var path = UnixFileLock.SocketPath(pipe);
        using var cts = new CancellationTokenSource(timeout);
        try
        {
            await (connect ?? ConnectAsync)(path, cts.Token);
            return Result.Occupied;
        }
        catch (OperationCanceledException) when (cts.IsCancellationRequested) { return Result.TimedOut; }
        catch (SocketException e) when (e.SocketErrorCode is SocketError.ConnectionRefused or SocketError.AddressNotAvailable or SocketError.HostNotFound) { return Result.Vacant; }
        catch (SocketException) { return Result.Occupied; } // Never unlink an endpoint whose state is unknown.
    }

    static async Task ConnectAsync(string path, CancellationToken ct)
    {
        using var socket = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
        await socket.ConnectAsync(new UnixDomainSocketEndPoint(path), ct);
    }

    // Resolve links as each component is traversed, before applying a later '..'.
    internal static bool InsideData(string pipe, string data)
    {
        var path = UnixFileLock.SocketPath(pipe);
        var current = Path.GetPathRoot(path)!;
        foreach (var part in path[current.Length..].Split('/', StringSplitOptions.RemoveEmptyEntries))
        {
            if (part == ".") continue;
            if (part == "..") { current = Path.GetDirectoryName(current) ?? current; continue; }
            var next = Path.Combine(current, part);
            FileSystemInfo? link;
            try { link = new FileInfo(next).ResolveLinkTarget(true); }
            catch (FileNotFoundException) { link = null; }
            catch (DirectoryNotFoundException) { link = null; }
            current = link?.FullName ?? next;
        }
        var root = DataFolder.CanonicalPath(data).TrimEnd('/');
        return current.Equals(root, StringComparison.Ordinal) || current.StartsWith(root + "/", StringComparison.Ordinal);
    }
}
