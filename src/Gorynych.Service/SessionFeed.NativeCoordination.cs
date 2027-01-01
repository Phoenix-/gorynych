using System.Text.Json.Nodes;
using Gorynych.Acp;
using Gorynych.Acp.Hosting;

namespace Gorynych.Service;

// This grant follows one adapter opening. It owns neither a connection
// nor a client lease. The coordinator sees only ordered root updates.
internal sealed class NativeSessionPeers(INativePeerOpening opening, string agent) : IDisposable
{
    internal string Agent => agent;
    internal McpServerStdio Server => opening.Server;
    internal bool Published { get; private set; }
    internal bool FullAccess => Volatile.Read(ref elevated);
    internal bool IsSenderOf(NativePeerInput input) => input.IsSender(opening);
    bool elevated;
    internal volatile bool Changing;
    internal void BeginConfiguration() => Changing = true;
    internal void EndConfiguration()
    {
        Changing = false;
        ReaderAvailable();
    }
    int disposed;

    internal void Configuration(JsonObject value)
    {
        if (value["configOptions"] is not JsonArray && value["modes"] is null) return;
        // The compatibility state reducer is not populated for native readers.
        // Mark a private copy without modifying the adapter's original patch.
        var state = new JsonObject
        {
            ["configOptions"] = value["configOptions"]?.DeepClone(),
            ["modes"] = value["modes"]?.DeepClone(),
        };
        UpstreamAcp.MarkFullAccess(agent, state);
        Volatile.Write(ref elevated, Conductor.IsFullAccess(state));
    }

    internal void Observe(NativeSessionUpdate item)
    {
        if (Volatile.Read(ref disposed) != 0) return;
        if (!item.History && UpdateMetadata.Text(item.Update["sessionUpdate"]) == "config_option_update")
            Configuration(item.Update);
        opening.Observe(item.Update, item.History);
    }

    internal void Cancel() => opening.Cancel();
    internal void ReaderAvailable() => opening.ReaderAvailable();

    internal bool Publish(SessionRecord record, bool supportsSteer, NativePeerSubmit submit) =>
        Published = Volatile.Read(ref disposed) == 0 && record.Agent == agent &&
            opening.Publish(record.SessionId, record.Cwd, record.Title, supportsSteer, submit);

    public void Dispose()
    {
        if (Interlocked.Exchange(ref disposed, 1) == 0) opening.Dispose();
    }
}

internal sealed partial class SessionFeed
{
    internal INativeUserObserver? NativeUserObserver { get; init; }

    internal sealed partial class NativeStream
    {
        internal long UserStops; // clientsGate
        internal NativeSessionPeers? Automatic;
        internal void RevokeAutomatic()
        {
            Interlocked.Exchange(ref Automatic, null)?.Dispose();
        }
    }

    // Retaking a busy host cannot rotate MCP. The editor still owns its
    // turn and can stop it. A later receipt can release only a stop that
    // preceded that exact user request on the same stream.
    internal Action? TrackUnpublishedInput(ClientConnection client)
    {
        if (NativeUserObserver is not { } observer) return null;
        lock (clientsGate)
        {
            if (native is not { Automatic: null } stream || stream.Link.NativeOwner is not { } owner ||
                stream.Readers.GetValueOrDefault(client) is not { } reader || !PublishedReader(reader) ||
                NativeViewerUnderGate || NativeSelection?.CanWrite(SessionId) != true) return null;
            var stops = stream.UserStops;
            return () =>
            {
                lock (clientsGate)
                    if (PublishedReader(reader) && stream.UserStops == stops && stream.Automatic is null)
                        observer.UserInputAccepted(new(owner.Name, SessionId));
            };
        }
    }

    internal void PublishAutomatic(ClientConnection client, SessionRecord record,
        Func<NativeSessionPeers, NativePeerSubmit> bind)
    {
        lock (clientsGate)
        {
            if (native is not { Automatic: { } opening } stream ||
                stream.Readers.GetValueOrDefault(client) is not { } reader || !PublishedReader(reader))
                return;
            if (opening.Published)
            {
                if (BorrowNativeReader(opening) is not null) opening.ReaderAvailable();
                return;
            }
            if (stream.AwaitingCreator || stream.InputRetired || !stream.GuardsInput || stream.Restriction is not null ||
                NativeViewerUnderGate || NativeSelection?.CanWrite(SessionId) != true ||
                !opening.Publish(record, Conductor.NativeSteerSupported(stream.Link), bind(opening)))
                stream.RevokeAutomatic();
        }
    }

    internal NativeReader? BorrowNativeReader(NativeSessionPeers opening)
    {
        lock (clientsGate)
            return native is { Automatic: { Published: true } current, InputRetired: false,
                    CurrentUnderGate: true, AwaitingCreator: false, Restriction: null, GuardsInput: true } stream &&
                current == opening && !NativeViewerUnderGate && NativeSelection?.CanWrite(SessionId) == true
                ? stream.Readers.Values.FirstOrDefault(PublishedReader) : null;
    }

    internal NativeSessionPeers? CurrentAutomatic()
    {
        lock (clientsGate)
            return native is { Automatic: { Published: true } opening, InputRetired: false,
                    CurrentUnderGate: true, AwaitingCreator: false, Restriction: null } stream &&
                !NativeViewerUnderGate && stream.Readers.Values.Any(PublishedReader) ? opening : null;
    }
}

public sealed partial class Conductor
{
    NativeSessionPeers? OfferAutomatic(string agent, string? root) =>
        NativeCatalog && options.NativePeers?.Offer(agent, root) is { } opening ? new(opening, agent) : null;

    // Run after the successful downstream response and reader activation.
    // The delegate must not retain the client that happened to open first.
    void PublishAutomatic(SessionFeed feed, ClientConnection client, SessionRecord record) =>
        feed.PublishAutomatic(client, record, opening => (input, ct) => SubmitNativePeerAsync(feed, opening, input, ct));
}
