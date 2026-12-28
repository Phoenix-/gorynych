namespace Gorynych.Tests;

public sealed partial class ClientV2FaceTests
{
    public static IEnumerable<object[]> NativeFollowRecoveryCases()
    {
        foreach (var adapter in new[] { "codex-acp", "claude-acp" })
        foreach (var versioned in new[] { false, true })
        foreach (var loaded in new[] { false, true })
        {
            foreach (var file in new[] { "intact", "rollback", "missing", "suffix", "edited" })
                yield return [adapter, versioned, loaded, file, "external", false];
            foreach (var mode in new[] { "short", "unavailable", "changes" })
                yield return [adapter, versioned, loaded, "intact", mode, true];
        }
    }

    [TestMethod]
    [DynamicData(nameof(NativeFollowRecoveryCases))]
    public Task NativeFollowAfterRestartWithAFormerServiceJournal(string adapter, bool versioned, bool loaded,
        string file, string source, bool checkpoint) =>
        RunHostJournalLoss(versioned, loaded, oldFirst: loaded, file, "evicted", verify: true, upstream: adapter,
            native: new(source, checkpoint, follow: true));

    [TestMethod]
    [DataRow("codex-acp", false)]
    [DataRow("claude-acp", false)]
    [DataRow("codex-acp", true)]
    [DataRow("claude-acp", true)]
    public Task NativeFollowFromExternalSessionReopensAtTheHarness(string adapter, bool corrupt)
    {
        var script = new NativeHistoryCase("changes");
        return DiscoverNativeHistoryAsync(adapter, script.Source(1), script.Source(2),
            corrupt ? "{\"position\":1,broken\n"u8.ToArray() : null, follow: true);
    }
}
