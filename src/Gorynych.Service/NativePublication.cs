using System.Text.Json.Nodes;
using Gorynych.Acp.JsonRpc;

namespace Gorynych.Service;

// Connection-wide positions with an explicit same-root predecessor. Only
// the receiving conductor can associate these with a local route lifetime.
internal sealed record NativePublication(object Route, NativeIngress.PublicationStep Step)
{
    internal const string PromptBinding = "gorynych/nativePromptBinding";
    internal const string Key = "gorynych/nativePublication";

    internal static JsonObject Encode(NativeIngress.PublicationStep step) => new()
    {
        ["connection"] = step.Next.Connection.ToString("D"),
        ["root"] = step.Next.Root,
        ["after"] = step.After,
        ["position"] = step.Next.Position,
    };

    internal bool Follows(NativePublication? previous) => previous is null
        ? Step.After == 0
        : ReferenceEquals(previous.Route, Route) &&
          previous.Step.Next == (Step.Next with { Position = Step.After });
}

public sealed partial class AgentHost
{
    // Access only under linksGate. Reopening on the same RPC also changes identity.
    Dictionary<string, object>? publicationRoutes;

    internal NativePublication? BindPublication(string root, JsonRpcConnection? source, JsonNode? node)
    {
        if (source is null || node is not JsonObject fields ||
            UpdateMetadata.Text(fields["root"]) != root ||
            !Guid.TryParseExact(UpdateMetadata.Text(fields["connection"]), "D", out var id) || id == Guid.Empty ||
            fields["after"] is not JsonValue a || !a.TryGetValue<long>(out var after) || after < 0 ||
            fields["position"] is not JsonValue p || !p.TryGetValue<long>(out var position) || position <= after)
            return null;
        return PublicationRoute(root, source, id) is { } route ? new(route, new(after, new(id, root, position))) : null;
    }

    internal object? PublicationRoute(string root, JsonRpcConnection source, Guid id)
    {
        return OnCurrentRoute<object?>(root, source, link =>
        {
            if (link.NativeConnectionId != id) return null;
            publicationRoutes ??= new(StringComparer.Ordinal);
            if (!publicationRoutes.TryGetValue(root, out var routeId))
                publicationRoutes.Add(root, routeId = new object());
            return routeId;
        }, null);
    }
}

internal sealed partial class SessionFeed
{
    // Access under the feed gate only. Publication means the feed applied
    // the frame and enqueued its live fanout, not receipt by a client.
    NativePublication? nativeFrontier;
    bool nativeDiscontinuous;

    void BreakPublication()
    {
        nativeFrontier = null;
        nativeDiscontinuous = true;
        nativeInputs = [];
    }

    void Published(NativePublication? publication)
    {
        if (publication == null || !publication.Follows(nativeFrontier))
            BreakPublication();
        else if (!nativeDiscontinuous)
            nativeFrontier = publication;
    }

    internal NativeIngress.Cursor? PublishedOn(object route) =>
        nativeFrontier is { } current && ReferenceEquals(current.Route, route) ? current.Step.Next : null;
}
