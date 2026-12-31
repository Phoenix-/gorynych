# Native sessions on a local machine (#207)

The opt-in runtime serves the adapter catalog and streams history from
the adapter. The editor uses one existing provider per agent and keeps
each provider's ID. Use the standard `acp --agent codex-acp` and
`acp --agent claude-acp` commands on the same service endpoint. An
editor started after the service exited can start it through the existing
logon task or directly. Only one native bridge claims a cold launch.

Use the [reviewed handoff](native-daily-handoff.md) to prepare an offline
editor copy, retain the previous installation and verify a local switch.
Changing the service data while agents are active is unsafe.

## Checking the packaged adapters

Run `node tools/adapter-bundle/smoke.mjs <extracted-install>` on Windows
to initialize both bundled adapters over ACP v1 and v2 without a live
harness. Add `--require-native-steer` for the native promotion check.
A successful v1 handshake or a declaration of Steer support alone
cannot establish that the adapter returns a verifiable insertion ID.

The pinned Codex adapter `2.18.0-gorynych.1` negotiates
`gorynych/steeringMessageId`. The published Claude adapter
`0.119.2-gorynych.2` advertises Steer but lacks that extension. The
ordinary smoke test warns for that exact pin. Strict mode fails.
Ordinary prompts and queued mail remain available. A working Claude
override on one machine does not establish support in a fresh install.

## Editor input and work controls

The scoped catalog bridge exposes image and embedded context support for
Codex and Claude. A writable `session/prompt` accepts ordered text, image,
resource link and embedded resource blocks. Check the actual route's
negotiated support before forwarding media. The service validates image
types, base64 and the 20 MiB per-block limit on images and embedded blobs.
Audio is disabled. Slash commands are ordinary adapter input. The adapter
decides which commands it recognizes. An inline command list on new or
resume enters the same ordered stream as later command updates.

The host returns the adapter's insertion ID separately from the native
echo. Only the echo supplies the editor's message body. The separate
[Steer](native-steering.md) operation still requires plain text.

For [ACP v2 work controls](https://agentclientprotocol.com/protocol/v2/tool-calls),
only a current writable reader can request `terminal/cancel` or
`tool_call/cancel` for the exact owning session, kind and ID with
`capabilities.cancel`. A final update, explicit withdrawal or verified
quiet owner clears the permission. Older hosts without the guarded write
do not expose this control. A stale position fails closed. Acceptance
does not imply exit. Wait for the adapter's terminal or tool update.
Neither operation sends `session/cancel`.

## Standalone transport

A minimal service `settings.json` in a fresh service data directory follows.

```json
{
  "agents": ["codex-acp", "claude-acp"],
  "hosts": "on",
  "nativeSessions": true,
  "upstreamAcpV2": true,
  "noPeers": true
}
```

The service needs an explicit list of one or both ACP adapters, ACP v2
on both sides, AHP off and journal shadow off. The default installation
without this setting keeps the original storage and protocol behavior.
The isolated `--native-test-*` profiles still require their own pipe
and data folder and cannot be combined with this setting.

Each editor connection is scoped by its bridge. An unscoped connection
uses the configured default agent. Each call to
[ACP v2 session/list](https://agentclientprotocol.com/protocol/v2/session-list)
forwards one page with its opaque cursor and optional absolute workspace.
An empty string is a valid next cursor. Missing and null end the walk.
Adapter failures are errors. A failed page must never look like the end
of a successfully empty directory.

A restored tab can request [session/resume](https://agentclientprotocol.com/protocol/v2/session-setup)
before any list call. The conductor resolves its native workspace on
that connection and requires a complete replay from the beginning.
The catalog has no pilot selection limit. The bounded transport window
and the concurrent opening budget are independent of catalog size
and history length. A provider ID collision fails closed. Listing
a root never acquires the session or grants permission to send.
The adapter supplies the root ID for a new tab. Publication waits for
the creator's response and the activated reader.

See [streaming](native-streaming.md) and [input and Steer](native-steering.md)
for replay boundaries, insertion acknowledgements and disconnects.
No previous service journal, prompt receipt or ownership grant is
consulted. An unacknowledged input stays unresolved. Incoming editor
requests cannot supply peer credentials or select another provider.

The native [v2 session capabilities](https://agentclientprotocol.com/protocol/v2/initialization)
omit client MCP transports and deletion. An editor can still use the
[archive](#archive) extension. Following [session setup](https://agentclientprotocol.com/protocol/v2/session-setup),
the service rejects a nonempty client `mcpServers` with `-32602` before
starting a host or looking up the session. The service supplies its
own private tool descriptor independently.

## Editor settings and titles

In the full catalog, `session/set_config_option` uses the caller's active
writable opening. The adapter receives the ACP v2 typed selection and returns
the current configuration. The host checks the stream position before the
write. The adapter decides whether a change is allowed during a turn and
when it takes effect. Waiting for its answer does not hold the input writer.
The service never retries a failed write or opens another session to apply it.

`session/set_title` also works on stored roots in the selected provider.
The adapter supplies the saved title. The service announces the list change.
Neither operation creates a prompt or restores an archived card.

The host projects confirmed responses into the same bounded stream as
adapter updates. A joining tab receives the latest root configuration
through its replay boundary. Coordination defers dispatch while either
opening changes settings and rechecks full access before sending. With
coordination disabled, the editor uses the same adapter calls. No settings
database or title overlay is required.

After a service upgrade, an earlier host can keep serving active work.
Changes to settings and titles require a host that reports ordered settings
on the private link. If it predates that support, finish work before
restarting the host. A service restart alone can reconnect to the same host.

The native bridge [retries a short interruption](native-streaming.md#losing-a-long-busy-tab-in-zed)
only before any output for that root. If a long busy tab stays read-only,
let the accepted turn finish and use **Reload Agent** for a fresh replay.
Do not resubmit the input.

## Maintenance

Use the usual `status`, `stop --agent <name>` and `start --agent <name>`
controls. A stop checks the host inventory as well as local turns and
questions. A surviving host may still own tabs before the editor has
reconnected. When no current idle position is available, a stop reports
the blocked session. Open that tab again to establish a complete read.
The host checks the position again at the actual close. An explicit
cancel remains a separate user action. A start releases the maintenance
hold and lets the next operation launch the adapter.

After an update a bridge can return before the previous build's host.
The native catalog starts empty, so the conductor checks the host slots
in `locks/` for each provider. Unix already uses these files to hold
the locks. On Windows the names identify which mutexes to check. The
files are empty and contain no session IDs or text. An old filename alone
never blocks a tab. While a live host has yet to report its sessions, a
resume waits for it or fails closed on timeout. A fresh host cannot take
over that tab during the wait.

For the first Windows upgrade from a build without these files, run the
**incoming** `Gorynych.Service.exe update <package> --install <directory>`
with the same pipe and data directory. Before restarting, this command
records the previous host slots from the running service's status.
A dry run does not write them. Later native hosts record their own slots.

A reader can see a terminal state before the service receives the host's
internal prompt result. If the terminal follows foreground activity for
that same pending prompt, closing a tab waits for the result without
an extra cancel. An idle page left over from an earlier turn cannot
suppress cancellation of a newly acknowledged prompt.

## Archive

Seed `native-archive/archive.json` in the new service data directory
before the editor makes its first list request. Flags are indexed by
adapter and exact native ID. A flag by itself cannot create a card.
The standard Gorynych archive extension remains available on ACP v2.
`_meta["gorynych/includeArchived"] = true` returns the adapter's entire
page, with a boolean `gorynych/archived` on each row. Filtering never
consumes the following cursor. An unreadable archive fails listing
without blocking a direct restore of a known session.

`_gorynych/archive` updates only this flag. Neither archiving nor
restoring opens a session. The service sends a list change and the
explicit flag in a session info update to its active readers. Accepted
input restores the card. A rejected request leaves it archived. Failure
to save that flag after insertion never changes the receipt.

## Local coordination

With `nativeSessions` enabled, omit `noPeers` to start one local
coordinator inside the service. Its files live in
`Gorynych-native-coordination` under the service data directory.
`noPeers: true` disables the coordinator. An unavailable coordinator
leaves native sessions usable. The status extension
`_meta["gorynych/nativeSessions"]` reports archive availability, peer
startup state and aggregate queue counts. It contains no grants or text.

Use the optional `nativePeerRoots` array for staged adoption. Each
element names an exact adapter and native ID, e.g.
`"codex-acp/01example"`. The command-line form is
`--native-peer-roots codex-acp/01example,claude-acp/02example`.
An explicit selection excludes new sessions whose IDs are unknown at
creation. Omit the selection for both providers. This only controls
peer tools. Editor access to the adapter catalogs is independent.

A fresh new or resume carries a private MCP descriptor to the upstream
adapter. Only a writable opening acknowledged to an editor can activate
it. A resumed root also needs an explicit idle state and an empty
background list at the response boundary. A reset to unknown without
a subsequent valid state and background list makes the replay incomplete.
The same user reader supplies ordered input and state updates. Peer
tools neither need their own replay nor keep an unused session loaded.
A new service cannot reuse an old tool token.

Queue and Steer share the editor's route and input checks. Steer targets
one current foreground turn. It never falls back to a new prompt. Sending
to a full-access session from a less privileged one requires an explicit
one-time approval at the sender. Cancelling work holds queued mail until
a new manual input in that same session.

The admission deadline ends when the letter has a durable write claim.
A live adapter can spend minutes compacting context before reporting its
message ID. Delivery requires both the receipt and matching user input.
If the opening disappears after dispatch, uncertainty stays local to the
destination. No automatic retry follows. See the [coordination notes](native-automatic-coordination.md)
for recovery, scope and failure cases.

## Timed process checks

Use a Release build of the synthetic adapters and
`GORYNYCH_TEST_REQUIRE_ISOLATION=1`. Run the following tests separately
from live adapter work. They never need editor windows or model access.

* `NativeProcessCatalogKeepsBothToolsDuringDelayedSteer` runs for both
  providers. With `GORYNYCH_TEST_NATIVE_COMPACTION=1`, the Codex fixture
  holds the native write for 215 seconds and checks both tools after
  the old two-minute deadline. A linked reply still has to arrive with
  one correction and no extra history request.
* `NativeProcessIdleUnloadsUnobservedTabWithAutomaticCoordination` needs
  `GORYNYCH_TEST_NATIVE_IDLE=1`. Each provider keeps one tab open and
  releases the other to the standard ten-minute idle timer. The previous
  grant must remain unusable after the second tab reopens. The test
  checks the subsequent exchange on the new grant.
