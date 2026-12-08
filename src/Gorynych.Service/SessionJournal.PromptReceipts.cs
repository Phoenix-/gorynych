using System.Text.Json.Nodes;
using Gorynych.Acp.Hosting;
using Gorynych.Acp.JsonRpc;

namespace Gorynych.Service;

public sealed partial class SessionJournal
{
    internal static readonly TimeSpan PromptReceiptRetention = TimeSpan.FromHours(24);
    const int RecentPromptReceiptCapacity = 4096;
    string PromptReceiptPath => path + ".prompt-receipts.json";

    internal readonly record struct PromptReceipt(string MessageId, bool Handed, bool Existing);

    /// <summary>Reserves a fresh message ID or reports the state of a prior reservation.</summary>
    internal PromptReceipt ReservePromptReceipt(string key, DateTimeOffset now)
    {
        lock (gate)
        {
            using var held = JournalLock();
            var receipts = ReadPromptReceipts();
            var expired = receipts.Where(item =>
                now - DateTimeOffset.FromUnixTimeMilliseconds(item.Value!["updatedAt"]!.GetValue<long>()) > PromptReceiptRetention).ToArray();
            if (expired.Length != 0)
            {
                var retained = Load(held).Select(TryParse)
                    .Where(row => UpdateMetadata.Text(row?["sessionUpdate"]) is "user_message" or "user_message_chunk")
                    .Select(row => UpdateMetadata.Text(row?["messageId"])).OfType<string>().ToHashSet(StringComparer.Ordinal);
                foreach (var item in expired)
                    if (!retained.Contains(item.Value!["messageId"]!.GetValue<string>())) receipts.Remove(item.Key);
            }
            if (receipts[key] is JsonObject known)
                return new PromptReceipt(known["messageId"]!.GetValue<string>(), known["handed"]!.GetValue<bool>(), Existing: true);

            if (receipts.Count >= (long)maxEntries + RecentPromptReceiptCapacity)
                throw new JsonRpcException(JsonRpcException.InternalError, "The session's keyed prompt receipt capacity is exhausted.");
            var messageId = SessionFeed.NewMessageId();
            receipts[key] = new JsonObject
            {
                ["messageId"] = messageId, ["handed"] = false, ["updatedAt"] = now.ToUnixTimeMilliseconds(),
            };
            WritePromptReceipts(receipts);
            return new PromptReceipt(messageId, Handed: false, Existing: false);
        }
    }

    // Refresh before appending, and again after dispatch. A stale owner never edits a
    // reservation made for a newer attempt at the same key.
    internal void UpdatePromptReceipt(string key, string messageId, DateTimeOffset now, bool handed)
    {
        lock (gate)
        {
            using var held = JournalLock();
            var receipts = ReadPromptReceipts();
            if (receipts[key] is not JsonObject row || UpdateMetadata.Text(row["messageId"]) != messageId ||
                row["handed"]!.GetValue<bool>())
                throw new IOException("The original keyed prompt reservation is no longer pending.");
            row["updatedAt"] = now.ToUnixTimeMilliseconds();
            row["handed"] = handed;
            WritePromptReceipts(receipts);
        }
    }

    internal void AbandonPromptReceipt(string key, string messageId)
    {
        lock (gate)
        {
            using var held = JournalLock();
            var receipts = ReadPromptReceipts();
            if (receipts[key] is not JsonObject row || UpdateMetadata.Text(row["messageId"]) != messageId ||
                row["handed"]!.GetValue<bool>()) return;
            receipts.Remove(key);
            WritePromptReceipts(receipts);
        }
    }

    JsonObject ReadPromptReceipts()
    {
        try
        {
            return JsonNode.Parse(File.ReadAllText(PromptReceiptPath)) as JsonObject
                ?? throw new IOException("Invalid keyed prompt receipts.");
        }
        catch (FileNotFoundException) { return []; }
        catch (System.Text.Json.JsonException e) { throw new IOException("Invalid keyed prompt receipts.", e); }
    }

    void WritePromptReceipts(JsonObject receipts) => AtomicFile.WriteAllText(PromptReceiptPath, receipts.ToJsonString(LineOptions));
}
