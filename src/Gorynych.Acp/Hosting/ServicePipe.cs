using System.IO.Pipes;
using System.Runtime.Versioning;
using System.Security.Principal;

namespace Gorynych.Acp.Hosting;

/// <summary>
/// The client end of the service's pipe, for every process that opens it: the stdio bridge,
/// <c>shutdown</c>, the peers server, the outside server and the test client
/// (docs/service-protocol.md, Endpoint).
/// </summary>
public static class ServicePipe
{
    /// <summary>
    /// Connects to the service's pipe, trying again until <paramref name="timeout"/> has passed.
    /// </summary>
    /// <returns>The connected pipe, or null when no service opened it in time.</returns>
    /// <exception cref="UnauthorizedAccessException">The pipe is there but its ACL refuses this
    /// process: a plain process and an elevated service.</exception>
    /// <exception cref="ForeignPipeException">The pipe is there but someone else owns it.</exception>
    public static Task<NamedPipeClientStream?> ConnectAsync(string pipe, TimeSpan timeout, CancellationToken ct = default)
    {
        if (!OperatingSystem.IsWindows()) return ConnectAsync(pipe, timeout, null, ct);
        using var identity = WindowsIdentity.GetCurrent();
        return ConnectAsync(pipe, timeout, new Identity(identity.User!, identity.Owner), ct);
    }

    /// <summary>Who the client is, for the owner check: its user and its token's default owner.</summary>
    [SupportedOSPlatform("windows")]
    internal sealed record Identity(SecurityIdentifier User, SecurityIdentifier? DefaultOwner);

    internal static async Task<NamedPipeClientStream?> ConnectAsync(string pipe, TimeSpan timeout, Identity? identity, CancellationToken ct)
    {
        var deadline = Environment.TickCount64 + (long)timeout.TotalMilliseconds;
        while (true)
        {
            var stream = Open(pipe);
            try
            {
                await stream.ConnectAsync(200, ct).ConfigureAwait(false);
                if (OperatingSystem.IsWindows()) CheckOwner(stream, pipe, identity!);
                return stream;
            }
            catch (TimeoutException)
            {
                await stream.DisposeAsync().ConfigureAwait(false);
                if (Environment.TickCount64 > deadline) return null;
            }
            catch
            {
                await stream.DisposeAsync().ConfigureAwait(false);
                throw;
            }
        }
    }

    /// <summary>The local endpoint path, following .NET's named-pipe normalization rules.</summary>
    public static string NormalizeName(string pipe)
    {
        ArgumentException.ThrowIfNullOrEmpty(pipe);
        if (OperatingSystem.IsWindows()) return Path.GetFullPath(@"\\.\pipe\" + pipe);
        return Path.GetFullPath(Path.IsPathRooted(pipe) ? pipe : Path.Combine(Path.GetTempPath(), "CoreFxPipe_" + pipe));
    }

    // On Windows, check the owner separately so plain and elevated clients can reach
    // a trusted service without granting the server impersonation rights.
    static NamedPipeClientStream Open(string pipe)
    {
        var normalized = NormalizeName(pipe);
        if (OperatingSystem.IsWindows())
        {
            const string prefix = @"\\.\pipe\";
            if (!normalized.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) throw new ArgumentException("Invalid pipe name", nameof(pipe));
            return new NamedPipeClientStream(".", normalized[prefix.Length..], PipeDirection.InOut, PipeOptions.Asynchronous, TokenImpersonationLevel.Identification);
        }
        // Preserve the framework's validation of relative names; absolute paths can use the normalized value.
        return new NamedPipeClientStream(".", Path.IsPathRooted(pipe) ? normalized : pipe, PipeDirection.InOut, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
    }

    [SupportedOSPlatform("windows")]
    static void CheckOwner(NamedPipeClientStream stream, string pipe, Identity identity)
    {
        var owner = stream.GetAccessControl().GetOwner(typeof(SecurityIdentifier)) as SecurityIdentifier;
        if (owner is not null && TrustsOwner(owner, identity.User, identity.DefaultOwner)) return;
        throw new ForeignPipeException($"the pipe {pipe} is owned by {owner?.Value ?? "nobody"}, so it is not this user's service");
    }

    /// <summary>The pipe is there, but its owner is not this user (<see cref="TrustsOwner"/>): no matter of elevation.</summary>
    public sealed class ForeignPipeException(string message) : UnauthorizedAccessException(message);

    /// <summary>
    /// Whether a pipe with this owner is the user's service: owned by the user, as a plain
    /// service's pipe is, which an elevated client of the same user may open too; or by the
    /// client's own default owner, as an elevated service's pipe is for an elevated client
    /// (BUILTIN\Administrators). A plain client so never trusts an elevated service, whose ACL
    /// refuses it anyway, and nobody trusts a pipe of another user's with the same name.
    /// </summary>
    [SupportedOSPlatform("windows")]
    public static bool TrustsOwner(SecurityIdentifier owner, SecurityIdentifier user, SecurityIdentifier? defaultOwner) =>
        owner == user || owner == defaultOwner;
}
