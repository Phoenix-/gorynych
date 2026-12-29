using System.Text.Json.Nodes;
using Gorynych.Acp.Hosting;
using Gorynych.Acp.JsonRpc;

namespace Gorynych.Service.Hosts;

internal static partial class NativeHostRead
{
    internal static JsonObject PilotCreation(NewStart start) => new()
    {
        ["pilot"] = start.Connection.ToString("D"), ["position"] = start.Position,
    };

    internal static JsonObject PilotPublished() => Envelope(new() { ["published"] = true });

    internal static async Task<bool> PublishPilotAsync(HostLink link, string root, string scope)
    {
        if (!link.NativeRead || link.Rpc.IsClosed) return false;
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        try
        {
            var request = Envelope(new() { ["root"] = root, ["publishPilot"] = scope });
            var result = await link.Rpc.SendRequestAsync(GorynychProtocol.MethodHostState, request, limit.Token)
                .WaitAsync(limit.Token);
            return !link.Rpc.IsClosed && result?["_meta"]?[Key]?["published"] is JsonValue flag &&
                flag.TryGetValue<bool>(out var confirmed) && confirmed;
        }
        catch (Exception e) when (e is IOException or JsonRpcException or OperationCanceledException or ObjectDisposedException)
        {
            return false;
        }
    }
}
