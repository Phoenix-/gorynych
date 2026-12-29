namespace Gorynych.Service;

// Private probe for the separate coordinator. The report stays pending
// while its notification is being admitted to the coordinator's mailbox.
// As in WithAssignmentReport, take the manifest lock before the mailbox.
internal sealed partial class ReportStore
{
    internal const string AcpNoticeForTests = "Result retained for retrieval. The separate mailbox owns the notice.";

    internal void TransferAcpNoticeForTests(string id, ReportIdentity expected, Action admit)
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
            if (info.Status == "retained" && info.DispositionReason == AcpNoticeForTests) return;
            if (info.Status != "pending") throw new InvalidOperationException("Report already has a disposition.");

            // This call has a stable request ID. If our own commit fails,
            // the unstarted mailbox entry is still pinned and cannot be sent.
            admit();
            item["status"] = "retained";
            item["reason"] = AcpNoticeForTests;
            item["terminalAt"] = Now().ToUnixTimeMilliseconds();
            Save(entries);
        }
    }
}
