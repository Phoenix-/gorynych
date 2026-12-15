using System.Text.Json;
using System.Text.Json.Nodes;
using Gorynych.Service;

namespace Gorynych.Tests;

static class LegacyStorageFixture
{
    internal static void Sessions(string path, params SessionRecord[] records) =>
        File.WriteAllText(path, JsonSerializer.Serialize(records.ToList(), ServiceJsonContext.Default.ListSessionRecord));

    internal static void Mailbox(string path, string id, string sender, string recipient, string text, bool delegation = false)
    {
        var source = new MailboxStore(Path.Combine(TestDirs.New(), "gorynych.db"));
        source.Accept(id, sender, recipient, text, delegation: delegation);
        File.WriteAllText(path, source.SnapshotForImport().ToJsonString());
    }

    internal static void Reports(string path, ReportStore source)
    {
        var backend = source.SqliteForTests!;
        var entries = backend.Load();
        var (prefix, next) = backend.Sequence();
        var manifest = new JsonObject
        {
            ["version"] = 1,
            ["bodyLimit"] = ReportStore.DefaultBodyLimit,
            ["totalLimit"] = ReportStore.DefaultTotalLimit,
            ["recordLimit"] = ReportStore.DefaultRecordLimit,
            ["pinnedLimit"] = ReportStore.DefaultPinnedLimit,
            ["entries"] = entries
        };
        File.WriteAllText(Path.Combine(path, "reports.json"), manifest.ToJsonString());
        File.WriteAllText(Path.Combine(path, "id-sequence.json"), new JsonObject { ["prefix"] = prefix, ["next"] = next }.ToJsonString());
    }
}
