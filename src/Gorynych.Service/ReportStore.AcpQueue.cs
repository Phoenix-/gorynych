namespace Gorynych.Service;

// Private probe for the separate coordinator. The report stays pending
// while its notification is being admitted to the coordinator's mailbox.
// As in WithAssignmentReport, take the manifest lock before the mailbox.
internal sealed partial class ReportStore
{
    // Both disposition changes run under the manifest lock. A transferred
    // notice stays pinned until its own exact queue sequence is settled.
    internal const string AcpNoticeForTests = "The separate mailbox owns the report notice.";

    internal ReportReceipt ReserveAcpReportForTests(ReportIdentity identity, string text, Func<bool> tryHoldSource)
    {
        if (string.IsNullOrWhiteSpace(text) || Utf8.GetByteCount(text) > Math.Min(bodyLimit, 16384))
            throw new ArgumentException("Expected one bounded UTF-8 result.", nameof(text));
        return ReserveCore(identity, null, tryHoldSource);
    }

    internal bool TransferAcpNoticeForTests(string id, ReportIdentity expected, Func<long> admit, Func<long, bool> settled)
    {
        ValidateId(id);
        using (AcquireManifest())
        {
            var entries = Load();
            var item = Find(entries, id);
            var info = Info(item);
            if (info.Identity != expected || expected.Cause != ReportCause.Delegation ||
                !info.ProducerAck || info.Delivery is not null || info.StoredOnly)
                throw new InvalidOperationException("No published assignment result for this pair.");
            if (info.Status == "retained" && info.DispositionReason == AcpNoticeForTests) return true;
            if (info.Status != "pending") throw new InvalidOperationException("Report already has a disposition.");

            if ((long?)item["acpNoticeSequence"] is { } sequence)
            {
                if (!settled(sequence)) return false;
                item["status"] = "retained";
                item["terminalAt"] = Now().ToUnixTimeMilliseconds();
            }
            else
            {
                // A failed commit leaves an unstarted, ineligible mailbox
                // entry. Admission uses a stable request ID on recovery.
                item["acpNoticeSequence"] = admit();
                item["reason"] = AcpNoticeForTests;
            }
            Save(entries);
            return (string?)item["status"] == "retained";
        }
    }

    internal bool OwnsAcpNoticeForTests(string id, ReportIdentity expected, long sequence)
    {
        ValidateId(id);
        using (AcquireManifest())
        {
            var item = Find(Load(), id);
            return (long?)item["acpNoticeSequence"] == sequence &&
                Info(item) is { Status: "pending", ProducerAck: true, DispositionReason: AcpNoticeForTests } info &&
                info.Identity == expected;
        }
    }
}
