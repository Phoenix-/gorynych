using Gorynych.Service;
using Boundary = Gorynych.Service.SessionFeed.ContinuationBoundary;
using Observation = Gorynych.Service.AgentHost.NativeWriter.Observation;

namespace Gorynych.Tests;

public sealed partial class ClientV2FaceTests
{
    static async Task CheckPublicationBoundaryAsync(NativeScope scope, SqliteNativeIngressStore store,
        Observation saved, CancellationToken ct)
    {
        var route = new object();
        async Task<SessionFeed> Open()
        {
            var feed = new SessionFeed(scope.Root, new SessionJournal(Path.Combine(TestDirs.New(), "feed"), 32));
            await feed.ObserveNativeInputAsync(new NativePublication(route, new(0, saved.Next)), null, null);
            return feed;
        }
        Task<Boundary> Probe(SessionFeed feed, Func<Task>? between = null) =>
            feed.ProbeContinuationAsync(scope, store, saved, () => feed.PublishedOn(route), ct, between);

        var clean = await Open();
        Assert.AreEqual(Boundary.Aligned, await Probe(clean));
        Assert.AreEqual(Boundary.Untracked, await clean.ProbeContinuationAsync(scope, store, saved,
            () => clean.PublishedOn(new object()), ct));
        Assert.AreEqual(Boundary.CursorMismatch, await Probe(clean, () => clean.ObserveNativeInputAsync(
            new NativePublication(route, new(saved.Next.Position, saved.Next with { Position = saved.Next.Position + 1 })),
            null, null)));

        var steer = await Open();
        Assert.AreEqual(Boundary.ServiceInput, await Probe(steer, async () =>
        {
            var result = await steer.PublishSteeredAsync([UserChunk("service", "work")], "service",
                null, null, () => { }, new(JournalUpdateFormat.InsertionEvidence.Response, null));
            Assert.IsNotNull(result.Position);
        }));
        // A fresh probe must reject the already published input as well.
        Assert.AreEqual(Boundary.ServiceInput, await Probe(steer));
        var receipt = await Open();
        Assert.AreEqual(Boundary.ServiceInput, await Probe(receipt, () =>
        {
            receipt.NativeReceiptChanged();
            return Task.CompletedTask;
        }));
        Assert.AreEqual(Boundary.ServiceInput, await Probe(receipt));
        Assert.AreEqual(saved.Next, store.ReadContinuation(scope, saved)!.End);
    }
}
