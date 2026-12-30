using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using Gorynych.Acp;
using Gorynych.Acp.JsonRpc;

namespace Gorynych.Service;

// Explicit test launches only. The supervisor pins the intended ACP stdio
// descriptor to one native address. Only the private resume carries the
// random token. Neither the command line of the service nor its data folder
// contains the token. Knowing a session ID is never sufficient.
internal sealed class NativePeerApprovals(IEnumerable<string> pins)
{
    readonly HashSet<string> pending = new(pins, StringComparer.Ordinal);
    readonly Lock gate = new();

    internal sealed record Offer(string Pin, McpServerStdio Server);

    internal static string Fingerprint(string adapter, string root, string name, string pipe, string token) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(
            new JsonArray(adapter, root, name, pipe, token).ToJsonString())));

    internal Offer Check(string adapter, string root, JsonNode servers)
    {
        var descriptor = Validate(servers, "gyn207-tools-");
        string pin = Fingerprint(adapter, root, descriptor.Name, descriptor.Args[2], descriptor.Args[4]);
        lock (gate) if (!pending.Contains(pin)) throw Conductor.NativeHistoryUnavailable();
        return new(pin, descriptor);
    }

    internal static McpServerStdio Automatic(JsonNode servers) => Validate(servers, "gyn-native-peers-");

    static McpServerStdio Validate(JsonNode servers, string prefix)
    {
        if (servers is not JsonArray { Count: 1 } list || list[0] is not JsonObject { Count: 5 } server ||
            UpdateMetadata.Text(server["type"]) != "stdio" ||
            UpdateMetadata.Text(server["name"]) is not { Length: 15 } name ||
            !name.StartsWith("pair_", StringComparison.Ordinal) || name.AsSpan(5).ContainsAnyExcept("0123456789abcdef") ||
            Environment.ProcessPath is not { } executable || UpdateMetadata.Text(server["command"]) != executable ||
            server["env"] is not JsonArray { Count: 0 } || server["args"] is not JsonArray { Count: 5 } args ||
            UpdateMetadata.Text(args[0]) != "peers" || UpdateMetadata.Text(args[1]) != "--pipe" ||
            UpdateMetadata.Text(args[2]) is not { } pipe || !pipe.StartsWith(prefix, StringComparison.Ordinal) ||
            !Guid.TryParseExact(pipe.AsSpan(prefix.Length), "N", out _) ||
            UpdateMetadata.Text(args[3]) != "--token" || UpdateMetadata.Text(args[4]) is not { } token ||
            !Guid.TryParseExact(token, "N", out _))
            throw Conductor.NativeHistoryUnavailable();
        // Rebuild the declaration, never pass through extension fields or environment.
        return new() { Name = name, Command = executable, Args = ["peers", "--pipe", pipe, "--token", token] };
    }

    internal void Take(Offer offer)
    {
        lock (gate) if (!pending.Remove(offer.Pin)) throw Conductor.NativeHistoryUnavailable();
    }
}

public sealed partial class Conductor
{
    internal NativePeerApprovals.Offer? CheckNativePeers(ClientConnection client, string root, JsonNode? servers)
    {
        if (!NativeRuntime || servers is null or JsonArray { Count: 0 }) return null;
        if (!NativePilot || !client.IsV2 || client.IsV2Bridge || client.Held.Count != 0 ||
            options.NativeSelection is not { Peers: { } pins } selection ||
            !selection.Writers.Contains(root, StringComparer.Ordinal)) throw NativeHistoryUnavailable();
        return pins.Check(selection.Adapter, root, servers);
    }
}
