using System.Collections.Concurrent;
using System.Text;
using System.Text.Json.Nodes;

namespace Gorynych.Tests;

public sealed partial class ClientV2FaceTests
{
    // One prompt on a dedicated test process. Observe the actual NDJSON order
    // before UpstreamV2Adapter. Never pass the captured result to the service.
    sealed class PromptFault(bool loseReply)
    {
        internal readonly bool LoseReply = loseReply;
        internal readonly ConcurrentQueue<string> Trace = new();
        internal readonly TaskCompletionSource<string> Result = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal readonly TaskCompletionSource<string> ObservedEcho = new(TaskCreationOptions.RunContinuationsAsynchronously);
        volatile string? request;
        string? root;

        internal void Arm(JsonObject frame)
        {
            if (request != null) throw new IOException("Unexpected second prompt");
            root = (string)frame["params"]!["sessionId"]!;
            request = frame["id"]!.ToJsonString();
        }

        internal bool Drop(JsonObject frame)
        {
            var key = request;
            if (key == null) return false;
            if (frame["method"] == null && frame["id"]?.ToJsonString() == key)
            {
                if ((string?)frame["result"]?["messageId"] is not { Length: > 0 } id)
                    throw new IOException("No successful prompt result to intercept");
                Trace.Enqueue($"result {id} {(LoseReply ? "drop" : "pass")}");
                Result.SetResult(id);
                return LoseReply;
            }
            if ((string?)frame["method"] != "session/update" ||
                (string?)frame["params"]?["sessionId"] != root ||
                frame["params"]?["update"] is not JsonObject row) return false;
            var kind = (string?)row["sessionUpdate"];
            bool drop = !LoseReply && kind is "user_message" or "user_message_chunk";
            Trace.Enqueue($"{kind} {(string?)row["messageId"]} {(drop ? "drop" : "pass")}");
            return drop;
        }
    }

    sealed class PromptFaultStream(Stream input, PromptFault fault) : Stream
    {
        readonly StreamReader reader = new(input, new UTF8Encoding(false), false);
        ReadOnlyMemory<byte> remainder;

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken ct = default)
        {
            if (buffer.IsEmpty) return 0;
            while (remainder.IsEmpty)
            {
                var line = await reader.ReadLineAsync(ct);
                if (line == null) return 0;
                if (line.Length == 0 || fault.Drop(JsonNode.Parse(line)!.AsObject())) continue;
                remainder = Encoding.UTF8.GetBytes(line + "\n");
            }
            int count = Math.Min(buffer.Length, remainder.Length);
            remainder[..count].CopyTo(buffer);
            remainder = remainder[count..];
            return count;
        }

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        protected override void Dispose(bool disposing)
        {
            if (disposing) reader.Dispose();
            base.Dispose(disposing);
        }
    }
}
