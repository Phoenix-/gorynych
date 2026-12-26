using System.Text.Json.Nodes;
using HybridSnapshot = Gorynych.Service.SqliteNativeIngressStore.HybridSnapshot;
using HybridTurn = Gorynych.Service.SqliteNativeIngressStore.HybridTurn;
using Writer = Gorynych.Service.AgentHost.NativeWriter;

namespace Gorynych.Service;

public sealed partial class AgentHost
{
    internal sealed partial class NativeWriter
    {
        // Test harness only. A capture has no authority to open or resume a session.
        internal bool CaptureHybrid { get; set; }

        internal async Task<NativeCommitResult> CommitHybridAsync(SessionFeed feed, CancellationToken ct)
        {
            if (!CaptureHybrid || feed.SessionId != scope.Root || !Current() ||
                await feed.FreezeHybridAsync(this, ct) is not { } snapshot ||
                !Owns(snapshot.Second.End)) return NativeCommitResult.Conflict;
            ct.ThrowIfCancellationRequested();
            return store.CommitHybrid(scope, token, snapshot);
        }
    }
}

internal sealed partial class SessionFeed
{
    // One bounded, subscriber-local observation. Freeze only at a complete
    // turn boundary. Nothing here is an instruction to dispatch or retry.
    internal sealed partial class HybridCapture(SessionFeed feed, Writer owner, Writer.Preview preview, HybridTurn? first)
    {
        internal SessionFeed Feed => feed;
        internal Writer.Preview Preview => preview;
        internal Writer Owner => owner;
        internal HybridTurn? First => first;
        readonly List<JsonObject> frames = [];
        (Guid Connection, string Service, string Native)? binding;
        int remaining = ReplayTailMaxBytes;
        bool invalid;

        internal void Bind((Guid Connection, string Service, string Native)? pair)
        {
            lock (frames)
            {
                if (binding != null || pair?.Connection != preview.Sample.Next.Connection) invalid = true;
                else binding = pair;
            }
        }

        internal async Task<bool> RecordAsync(Task<bool> write, JsonNode? parameters, bool batched)
        {
            bool ok = await write;
            lock (frames)
            {
                if (invalid) return ok;
                if (!ok || batched || UpdateMetadata.Text(parameters?["sessionId"]) != feed.SessionId ||
                    parameters?["update"] is not JsonObject row || frames.Count >= ReplayTailMaxRows ||
                    (remaining -= System.Text.Encoding.UTF8.GetByteCount(row.ToJsonString())) < 0)
                    invalid = true;
                else frames.Add(row.DeepClone().AsObject());
            }
            return ok;
        }

        internal HybridTurn? Snapshot(Writer.Extension extension, NativeIngress.Cursor after, int skip)
        {
            lock (frames)
            {
                if (invalid || binding is not { } pair || extension.Rows.Length <= skip ||
                    extension.End.Position <= after.Position) return null;
                return new(after, extension.End, extension.Rows[skip..], frames.ToArray(), pair);
            }
        }
    }

    internal async Task<HybridSnapshot?> FreezeHybridAsync(Writer writer, CancellationToken ct)
    {
        if (Clients().Where(c => c.DiagnosticWriter == writer && c.Hybrid?.Feed == this).ToArray()
                is not [var client] || client.Hybrid is not { } capture ||
            await writer.ExtensionAsync(capture.Preview, ct) is not { } extension) return null;
        if (capture.First is not { } first) return null;
        if (NativeRangeProof.Create(first.After.Position, first.End, first.Source) !=
            NativeRangeProof.Create(first.After.Position, first.End, extension.Rows.Take(first.Source.Length).ToArray()))
            return null;

        HybridTurn? second;
        await gate.WaitAsync(ct);
        try
        {
            if (Retired || client.Rpc.IsClosed || !Clients().Contains(client) || client.Hybrid != capture ||
                Interlocked.Read(ref nativeReceiptVersion) != 0 || !writer.Owns(extension.End)) return null;
            second = capture.Snapshot(extension, first.End, first.Source.Length);
        }
        finally { gate.Release(); }
        return second != null && NativeHybridPreview.Covers(second.After, second.Source, second.Wire, second.Binding)
            ? new(capture.Preview, first, second) : null;
    }
}
