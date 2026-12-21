using System.Text.Json;
using System.Text.Json.Nodes;
using Gorynych.Acp;
using Gorynych.Acp.JsonRpc;
using V2 = Gorynych.Acp.V2;

namespace Gorynych.Service;

/// <summary>Negotiates the protocol for a new upstream ACP connection before any session request.</summary>
internal abstract record UpstreamAcpHandshake
{
    // The pinned generated schemas predate session/options.
    internal bool SupportsOptions { get; init; }
    internal sealed record Version1(InitializeResponse Response) : UpstreamAcpHandshake;
    internal sealed record Version2(V2.InitializeResponse Response) : UpstreamAcpHandshake;

    const int UnsupportedProtocolVersion = -32022;

    // Cursors are a v1 extension outside our pinned types, advertised before the
    // initialize reply says whether the peer offers sessionRead.
    internal static JsonObject OfferReadCursors(JsonObject initialize)
    {
        if (initialize["clientCapabilities"] is not JsonObject capabilities)
            initialize["clientCapabilities"] = capabilities = new JsonObject();
        if (capabilities["session"] is not JsonObject session)
            capabilities["session"] = session = new JsonObject();
        session["cursors"] = new JsonObject();
        return initialize;
    }

    internal static async Task<UpstreamAcpHandshake> InitializeAsync(
        JsonRpcConnection rpc, InitializeRequest v1, V2.ClientCapabilities? v2Capabilities, CancellationToken ct, bool offerReadCursors = false)
    {
        var identity = v1.ClientInfo ?? throw new ArgumentException("ACP v2 requires client implementation info.", nameof(v1));
        var legacy = AcpJson.ToNode(v1)!.AsObject();
        if (offerReadCursors) OfferReadCursors(legacy);
        var v2 = new V2.InitializeRequest
        {
            ProtocolVersion = V2.AcpMethods.ProtocolVersion,
            Info = new V2.Implementation
            {
                Name = identity.Name, Title = identity.Title, Version = identity.Version, Meta = identity.Meta,
            },
            Capabilities = v2Capabilities,
            Meta = v1.Meta,
        };
        var offer = JsonSerializer.SerializeToNode(v2, V2.AcpV2JsonContext.Default.InitializeRequest)!.AsObject();
        // Preserve the v1 fields in the offer. An agent selecting v1 may reject a second initialize.
        offer["clientInfo"] = legacy["clientInfo"]!.DeepClone();
        if (legacy["clientCapabilities"] is { } capabilities)
            offer["clientCapabilities"] = capabilities.DeepClone();

        JsonNode? reply;
        var requested = V2.AcpMethods.ProtocolVersion;
        try
        {
            reply = await rpc.SendRequestAsync(AcpMethods.Agent.Initialize, offer, ct);
        }
        catch (JsonRpcException e) when (e.Code == UnsupportedProtocolVersion)
        {
            requested = AcpMethods.ProtocolVersion;
            reply = await rpc.SendRequestAsync(AcpMethods.Agent.Initialize, legacy, ct);
        }

        if (reply is JsonObject result && result["protocolVersion"] is JsonValue field && field.TryGetValue<int>(out var version))
        {
            if (version == AcpMethods.ProtocolVersion)
                return new Version1(AcpJson.FromNode<InitializeResponse>(result)!)
                { SupportsOptions = result["agentCapabilities"]?["sessionCapabilities"]?["options"] is JsonObject };
            if (version == V2.AcpMethods.ProtocolVersion && version == requested)
            {
                var response = result.Deserialize(V2.AcpV2JsonContext.Default.InitializeResponse)!;
                if (response.Info is not null) return new Version2(response)
                { SupportsOptions = result["capabilities"]?["session"]?["options"] is JsonObject };
            }
        }
        throw new JsonRpcException(JsonRpcException.InternalError, "Upstream initialize returned an invalid protocol version or response.");
    }
}
