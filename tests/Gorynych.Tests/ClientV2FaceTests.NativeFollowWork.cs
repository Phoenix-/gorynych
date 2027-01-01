using System.Text.Json.Nodes;
using Gorynych.Acp.JsonRpc;
using Gorynych.Service;

namespace Gorynych.Tests;

public sealed partial class ClientV2FaceTests
{
    static List<JsonObject> FollowWorkRows() =>
    [
        FollowRow("""{"sessionUpdate":"user_message","messageId":"m","content":[{"type":"image","data":"AQI=","mimeType":"image/png"}]}"""),
        FollowRow("""{"sessionUpdate":"terminal_update","terminalId":"m","output":{"data":""},"command":"cmd","capabilities":{"kill":true}}"""),
        FollowRow("""{"sessionUpdate":"tool_call_update","toolCallId":"m","content":[],"rawInput":{"_meta":{"gorynych/hostSeq":1}},"capabilities":{"cancel":true}}"""),
        FollowRow("""{"sessionUpdate":"tool_call_content_chunk","toolCallId":"m","content":{"type":"terminal","terminalId":"m"}}"""),
        FollowRow("""{"sessionUpdate":"terminal_output_chunk","terminalId":"m","data":"output"}"""),
        FollowRow("""{"sessionUpdate":"terminal_update","terminalId":"m","exitStatus":{"exitCode":0}}"""),
        FollowRow("""{"sessionUpdate":"tool_call_update","toolCallId":"m","status":"completed","rawOutput":{"code":0}}"""),
        FollowRow("""{"sessionUpdate":"compaction_update","compactionId":"m","summary":[]}"""),
        FollowRow("""{"sessionUpdate":"compaction_summary_chunk","compactionId":"m","content":{"type":"text","text":"summary"}}"""),
        FollowRow("""{"sessionUpdate":"compaction_update","compactionId":"m","status":"completed"}"""),
        FollowRow("""{"sessionUpdate":"replay_complete"}"""),
        FollowRow("""{"sessionUpdate":"state_update","state":"idle","background":[]}"""),
    ];

    [TestMethod]
    public async Task NativeFollowReplaysWorkAndDoesNotConvertChunksOrAdvertiseControls()
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var ct = limit.Token;
        await using var lab = new FollowLab(ring: 4, work: true) { History = _ => FollowWorkRows() };
        await using var first = await ConnectAsync(lab.Service, 2, ct);
        await using var joined = await ConnectAsync(lab.Service, 2, ct);
        await FollowLab.Open(first, ct);
        var expected = FollowWorkRows();
        expected[1].Remove("capabilities");
        expected[2].Remove("capabilities");
        NativeHistoryCase.Exact(first, expected);
        var tail = new[]
        {
            FollowRow("""{"sessionUpdate":"terminal_output_chunk","terminalId":"live","data":"begin"}"""),
            FollowRow("""{"sessionUpdate":"tool_call_content_chunk","toolCallId":"live","content":{"type":"terminal","terminalId":"live"}}"""),
            FollowRow("""{"sessionUpdate":"terminal_output_chunk","terminalId":"live","data":"end"}"""),
            FollowRow("""{"sessionUpdate":"compaction_summary_chunk","compactionId":"live","content":{"type":"text","text":"append"}}"""),
        };
        foreach (var row in tail) await lab.EmitAsync(row);
        await LinkHarness.Until(() => first.Rows.Count >= expected.Count + tail.Length, "work continuation").WaitAsync(ct);
        NativeHistoryCase.Exact(first, [..expected, ..tail]);
        await FollowLab.Open(joined, ct);
        NativeHistoryCase.Exact(joined, [..expected.SkipLast(2),
            FollowRow("""{"sessionUpdate":"terminal_update","terminalId":"live","output":{"data":""}}"""), tail[0],
            FollowRow("""{"sessionUpdate":"tool_call_update","toolCallId":"live","content":[]}"""), tail[1], tail[2],
            FollowRow("""{"sessionUpdate":"compaction_update","compactionId":"live","summary":[]}"""), tail[3],
            ..expected.TakeLast(2)]);
        await lab.ActiveAsync(2, ct);
        Assert.AreEqual(1, lab.Resumes);
        Assert.IsFalse(File.Exists(lab.Journal));
    }

    [TestMethod]
    [DataRow("disabled")]
    [DataRow("terminal-late")]
    [DataRow("wrong-terminal")]
    [DataRow("terminal-output")]
    [DataRow("orphan-tool")]
    [DataRow("orphan-compaction")]
    [DataRow("orphan-output")]
    [DataRow("unsupported")]
    [DataRow("image")]
    [DataRow("background")]
    [DataRow("wrong-id")]
    public async Task NativeFollowCannotSilentlyDropWork(string fault)
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var ct = limit.Token;
        var rows = FollowWorkRows();
        switch (fault)
        {
            case "terminal-late": (rows[1], rows[3]) = (rows[3], rows[1]); break;
            case "wrong-terminal": rows[3]["content"]!["terminalId"] = "missing"; break;
            case "terminal-output": rows[1]["output"] = "unexpected"; break;
            case "orphan-tool": rows[2].Remove("content"); break;
            case "orphan-compaction": rows[7].Remove("summary"); break;
            case "orphan-output": rows[1].Remove("output"); break;
            case "unsupported": rows[3]["content"]!["type"] = "future"; break;
            case "image": rows[0]["content"]![0]!.AsObject().Remove("data"); break;
            case "background": rows[^1]["background"]!.AsArray().Add(new JsonObject { ["type"] = "terminal", ["terminalId"] = "m" }); break;
            case "wrong-id": rows[9]["compactionId"] = " "; break;
        }
        await using var lab = new FollowLab(work: fault != "disabled") { History = _ => rows };
        await using var first = await ConnectAsync(lab.Service, 2, ct);
        await Assert.ThrowsExactlyAsync<JsonRpcException>(() => FollowLab.Open(first, ct));
        Assert.IsEmpty(first.RoutedRows);
        Assert.IsEmpty(lab.Feed.Clients());
        Assert.IsFalse(File.Exists(lab.Journal));
    }
}
