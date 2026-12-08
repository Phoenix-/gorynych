# ACP types

`Gorynych.Acp` carries the Agent Client Protocol v1 and v2 types and a JSON-RPC 2.0 connection.

## Why generated

There is no official ACP SDK for .NET (the agentclientprotocol organization ships Rust,
TypeScript, Python, Kotlin and Java). As of November 2026 the community packages on NuGet
either stopped a year ago (`nuskey8/acp-csharp`) or track older schema releases
(`timxx/dotacp`, `vezaynk/acpkit` at schema v1.21). So the types are generated from the
official schema release, vendored under `schema/acp/<version>/` (`schema.json`,
`meta.json`, both unchanged from
https://github.com/agentclientprotocol/agent-client-protocol/releases).

To move to a new schema release, add its folder and run:

```
dotnet run --project tools/Gorynych.AcpGen -- . v1.35.0
dotnet run --project tools/Gorynych.AcpGen -- . v2.0.0-beta.5
```

The outputs, `src/Gorynych.Acp/Generated/Acp.g.cs` and `Acp.V2.g.cs`, are checked in. V2 lives in `Gorynych.Acp.V2` with its own `AcpV2JsonContext`. The upstream adapter link and the preview client face use it. The v2 pin is [schema-v2.0.0-beta.5](https://github.com/agentclientprotocol/agent-client-protocol/releases/tag/schema-v2.0.0-beta.5), checked on 8 December 2026.

The default pin is `v1.35.0`, from [schema-v1.35.0](https://github.com/agentclientprotocol/agent-client-protocol/releases/tag/schema-v1.35.0). It includes client system prompts and the subagent session definitions and variants previously supplied by our preview overlay. The overlay's `Usage` definition is no longer needed: the release's idle state does not reference it. No preview overlay remains. These types alone do not enable subagents.

## Mapping rules

- An object definition becomes a sealed class; required properties are non-nullable,
  optional ones nullable and omitted when null. `_meta` becomes `Meta` (`JsonObject?`).
- A string enumeration (`oneOf`/`anyOf` of `const` strings) becomes an *open* enum: a
  `readonly record struct` with one static property per known value. Unknown values
  deserialize instead of failing, because ACP adds values between releases.
- A discriminated union (`discriminator.propertyName`, or variants with a `const` property)
  becomes an abstract base class with a generated converter:
  - a variant that is just a reference to a definition used nowhere else makes that
    definition the derived class (`TextContent : ContentBlock`, `ToolCall : SessionUpdate`);
  - other variants get a class named base + variant (`SessionUpdateAgentMessageChunk`);
  - a variant without the discriminator (`McpServerStdio`) is chosen when the property is absent;
  - v1 config option values accept an unknown discriminator with a string value as `value_id`; v2 instead keeps unknown types as raw extensions;
  - an unrecognized discriminator otherwise yields `Base.Unknown`, which keeps the raw JSON and writes
    it back unchanged, so a conductor can forward variants it does not know.
- V2 `state_update` combines its outer `sessionUpdate` discriminator with the nested
  `state` union in a `SessionUpdateStateUpdate.State` property.
- An untagged union of objects is flattened into one class with every variant's properties.
- Anything else (`RequestId`, `ElicitationContentValue`, extension payloads) stays `JsonNode`.
- All metadata is source-generated (`AcpJsonContext`), so the library is Native AOT
  compatible and reflection-based serialization is disabled repository-wide.

## JSON-RPC

`JsonRpcConnection` speaks JSON-RPC 2.0 over any duplex byte stream, one message per line,
which is the ACP stdio framing. Requests from the peer run concurrently; notifications are
handled in arrival order before a later response completes, so a prompt's
`session/update` notifications always precede its result. Cancelling an outgoing request
sends `$/cancel_request`; an incoming one cancels the handler's token. `DuplexLink` joins
an in-process client and agent with two in-memory pipes.
