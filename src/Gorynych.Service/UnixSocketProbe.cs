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
    internal static string ResolvePath(string pipe, bool followFinalLink)
    {
        var path = UnixFileLock.SocketPath(pipe);
        var current = Path.GetPathRoot(path)!;
        var parts = path[current.Length..].Split('/', StringSplitOptions.RemoveEmptyEntries);
        for (var index = 0; index < parts.Length; index++)
        {
            var part = parts[index];
            if (part == ".") continue;
            if (part == "..") { current = Path.GetDirectoryName(current) ?? current; continue; }
            var next = Path.Combine(current, part);
            if (!followFinalLink && index == parts.Length - 1) { current = next; continue; }
            FileSystemInfo? link;
            try { link = new FileInfo(next).ResolveLinkTarget(true); }
            catch (FileNotFoundException) { link = null; }
            catch (DirectoryNotFoundException) { link = null; }
            current = link?.FullName ?? next;
        }
        return current;
    }

    internal static bool InsideData(string pipe, string data)
    {
        var current = ResolvePath(pipe, followFinalLink: true);
        var root = DataFolder.CanonicalPath(data).TrimEnd('/');
        var comparison = OperatingSystem.IsMacOS() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        return current.Equals(root, comparison) || current.StartsWith(root + "/", comparison);
    }

    // FileStream.Open can block indefinitely on a FIFO. A timed-out inspection fails closed;
    // the service exits, so any blocked thread-pool worker does not keep the process alive.
    internal static async Task<(bool Refuse, string Path)> InspectAsync(string pipe, TimeSpan timeout)
    {
        var fallback = UnixFileLock.SocketPath(pipe);
        try
        {
            return await Task.Run(() =>
            {
                var refuse = RefusesNonSocket(pipe, out var path);
                return (refuse, path);
            }).WaitAsync(timeout);
        }
        catch (TimeoutException) { return (true, fallback); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException) { return (true, fallback); }
    }

    // Only ENXIO positively identifies a socket. Anything else that exists or cannot be
    // identified is refused; FileStream can report EAGAIN for an exclusively held file.
    internal static bool RefusesNonSocket(string pipe, out string path)
    {
        path = ResolvePath(pipe, followFinalLink: false);
        try
        {
            if (new FileInfo(path).LinkTarget is not null) return true;
            if (Directory.Exists(path)) return false; // Preserve the listener's existing directory handling.
            using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            return true;
        }
        catch (FileNotFoundException) { return false; }
        catch (DirectoryNotFoundException) { return false; }
        catch (IOException e) when ((e.HResult & 0xffff) == 6) { return false; } // ENXIO: Unix socket
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return true; }
    }
}
