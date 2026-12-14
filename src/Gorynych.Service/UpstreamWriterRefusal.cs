using System.Text.Json.Nodes;
using Gorynych.Acp.JsonRpc;

namespace Gorynych.Service;

/// <summary>Recognizes the upstream adapters' structured refusal to take a second writer.</summary>
internal static class UpstreamWriterRefusal
{
    internal static string? Holder(string agent, JsonRpcException error)
    {
        if (agent is not ("claude-acp" or "codex-acp") || error.Code != JsonRpcException.InvalidRequest ||
            UpdateMetadata.Text((error.ErrorData as JsonObject)?["reason"]) != "thread_active_writer") return null;
        if (agent == "codex-acp") return "another Codex client";
        return UpdateMetadata.Text((error.ErrorData?["held"] as JsonObject)?["entrypoint"]) switch
        {
            "cli" => "Claude Code in a terminal",
            "sdk-ts" => "a Claude Code process from the TypeScript SDK",
            "sdk-py" => "a Claude Code process from the Python SDK",
            "sdk-cli" => "a headless Claude Code process",
            _ => "another Claude Code process",
        };
    }

    internal static JsonRpcException Explain(JsonRpcException error, string holder) =>
        new(error.Code, $"This session is open in {holder}. Close it there and try again.", error.ErrorData?.DeepClone());
}
