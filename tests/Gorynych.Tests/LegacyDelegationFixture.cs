using System.Text.Json.Nodes;
using Gorynych.Acp.Hosting;
using Gorynych.Service;

namespace Gorynych.Tests;

// Construct historical delegation records for tests of their retained delivery and report behavior.
internal static class LegacyDelegationFixture
{
    internal static Task<JsonNode?> AcceptAsync(Conductor service, JsonObject request)
    {
        var meta = request["_meta"]!;
        var token = (string)meta[GorynychProtocol.MetaPeerToken]!;
        var sender = service.Store.All().Single(r => r.PeerToken == token).SessionId;
        return service.AcceptMailboxAsync(sender, (string)request["sessionId"]!, (string)request["text"]!,
            (string)meta[GorynychProtocol.MetaMessageRequestId]!, false, CancellationToken.None, delegation: true);
    }
}
