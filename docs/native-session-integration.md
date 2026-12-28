# Native text sessions in the conductor (#207)

## Decision

Use the adapter's [ACP v2 replay from the beginning](https://agentclientprotocol.com/protocol/v2/session-setup)
as the full history of an existing root. This covers a conversation created in
the harness, a first visit from Gorynych, a previous visit with a local journal
and reopening after losing that journal. A migration must leave the harness's
files alone. Keep client obligations such as existing prompt receipts with
their original owner. Neither a transcript nor a missing transcript answers
whether a particular key can be sent again.

The [one-shot reader](native-history-open.md) established this baseline.
The integration uses the same service and adapter host for a live subscription.
The adapter supplies message identity, content and current state. The conductor
keeps one in-memory opening and a position for each connected reader. A new
client on that opening can see the history and its continuation without a
second request to the adapter.

This is a test-only path. There is no settings switch, public extension, deployment
or change to the default reader. The test host must negotiate upstream v2 and
have a dedicated `NativeIngress`. The client connects over ACP v2.

| Conductor options | Scope |
| --- | --- |
| `NativeHistoryRootForTests` | One-shot replay of an idle root. |
| That root and `FollowNativeHistoryForTests` | Shared replay and live text. New input is disabled. |
| `NativeNewAdapterForTests` and `FollowNativeHistoryForTests` | One creation in an isolated conductor. Plain unkeyed text input is allowed on the created opening. |

The two selectors are mutually exclusive for creation. A later opening, even
on the same RPC, cannot inherit permission from a previous `session/new`.
No setting is written to a real service or an agent.

## From opening to live output

1. [Conductor.NativeHistory.cs](../src/Gorynych.Service/Conductor.NativeHistory.cs)
   admits an existing session only with `replayFrom: { "type": "start" }`.
   A client position in a local journal has no meaning here. The first client
   triggers one adapter resume. A returning conductor needs a fresh opening
   even when the adapter host survived. A second client on the same opening
   joins the in-memory stream. Concurrent opens on the same client cannot
   install a second subscription.
2. [NativeIngress.Follow.cs](../src/Gorynych.Service/NativeIngress.Follow.cs)
   retains the selected opening independently of the shorter live ring.
   Each pull fixes its upper position once. Pages carry up to 256 rows with
   a 512 KiB target, allowing one larger retained row by itself. Other roots
   can advance the position without adding a row. The opening queue and the
   shared projection each have a 65,536-row and 64 MiB payload limit. These
   are separate limits on serialized data. They do not measure total process
   memory. The opening queue releases rows as it serves them.
3. The last page arms one change notification under the same lock as the read.
   A later append wakes the reader even if the reply is still on the wire.
   The private `_gorynych/host_state` exchange uses `_meta["gorynych/nativeRead"]`.
   A notification only prompts another pull. All rows still come from a
   checked range on the current host connection. The client never receives
   the private cursor, a local checkpoint or the internal notification.
4. [NativeTranscript.cs](../src/Gorynych.Service/NativeTranscript.cs) validates
   a whole pull before publication. Keep the order of full replacements, clears
   and appends by session, message kind and ID. A [live chunk](https://agentclientprotocol.com/protocol/v2/prompt-lifecycle)
   can start a message. During replay, reconstruction with chunks requires
   explicit initial content. If the opening saw a new message as live chunks,
   a later reader receives an empty content array under the same kind and ID
   before its first chunk. Omitted content preserves the previous value.
   A malformed replay, unknown state, unsupported block, tool, child or
   background task stops the text reader.
5. [SessionFeed.NativeFollow.cs](../src/Gorynych.Service/SessionFeed.NativeFollow.cs)
   registers a reader before downstream output. Its initial replay ends with one
   `replay_complete`. Current state follows the marker. For a joining client,
   combine current session information and usage fields, including
   [metadata patches](https://agentclientprotocol.com/protocol/v2/extensibility#metadata-patches).
   A whole-map clear followed by a patch remains two operations. Old notices
   are transient. The reader then drains a fixed suffix and switches to its
   own live position after the successful response is written. Another
   subscriber does not wait on this client's output. A cancelled join leaves
   the shared pull available to the other readers.

Check the connection and opening again at the actual JSON-RPC write gate
for each outgoing frame. No host lookup over the wire or SQLite I/O runs
inside that check. A frame already admitted may finish. A lost opening,
eviction or unsupported event can leave a partial replay. The pending RPC
fails or the active test client's dedicated connection closes. Reopen from
the beginning. Silent continuation across that boundary would hide a gap.

## New sessions and input

[Conductor.NativeSession.cs](../src/Gorynych.Service/Conductor.NativeSession.cs)
samples the connection and position before `session/new` on an isolated host.
After the actual session ID arrives, read the retained interval for that root.
This includes early updates from before the response. A collision, a lost
interval or another route fails the opening. The first client receives no
replay marker for creation. Activate only after the successful response.
A joining reader needs an actual current state before its resume can succeed.

For one ordinary text block, the host reuses its adapter insertion response
path. An ephemeral attempt token associates the numbered host response with
the pending request. It is stripped before the adapter call and never names
a message. Check the original client subscription and route at dispatch.
The public response takes the adapter's `messageId`. The actual user message
takes its content from the native stream, even if it differs from the submitted
text or arrives before the response. Equal text has no role in this association.

* Before dispatch, cancellation or loss of the opening prevents the request.
  After dispatch, a client disconnect leaves the turn running. A real response
  can confirm insertion even after an explicit cancellation.
* An echo alone, an empty ID, an injected-only result or a lost response cannot
  confirm insertion. Never resend automatically. A successful response proves
  insertion at the adapter. It gives no crash durability or consumption guarantee.
* A client cancellation belongs to its current opening. Recheck it under the
  host write gate. Do not send it to a replacement or create a mailbox hold.
  Closing a reader waits for the dispatched turn and refreshes the stream
  before accepting idle. The previous idle can still be visible after the
  response to a new prompt. Deliver the terminal to the closing reader.
* Reject a keyed submission before lookup, reservation or refresh on this path.
  Preserve old receipts even if the visible transcript uses different IDs.
  Commands, Steer, application mail and other content types are outside the
  experiment.

The catalog keeps the new root and its location. The experiment neither
journals messages nor stores a second message ID, provisional title or new
receipt. It does not repair or delete old files. During a restart a fresh
history can legitimately differ from the last view, including the loss of
an acknowledged user input. Report what the adapter can return.

## Verification

Run the offline controls from the repository root with

```powershell
dotnet test --project tests/Gorynych.Tests -c Release --filter "FullyQualifiedName~NativeFollow|FullyQualifiedName~ClientV2FaceTests.NativeSession|FullyQualifiedName~ClientV2FaceTests.NativeHistory"
```

[Host range tests](../tests/Gorynych.Tests/NativeFollowTests.cs) include
5,000 rows over a four-row live ring, unrelated traffic, empty advances, a
replaced watch and deliberate loss. [Reader tests](../tests/Gorynych.Tests/ClientV2FaceTests.NativeFollow.cs)
cover concurrent replay, a slow reader, updates during output, activation
after the response and unchanged receipts. [Restart tests](../tests/Gorynych.Tests/ClientV2FaceTests.NativeFollowRestart.cs)
cover both journal formats, surviving and fresh hosts, external edits,
previous client positions and missing or stale local data.
[Input tests](../tests/Gorynych.Tests/ClientV2FaceTests.NativeSession.cs) use
a real adapter host with scripted ACP peers. They include an echo on either
side of the response, equal requests with distinct IDs, different native
content, cancellation, missing acknowledgments and reusing a connection
while a write waits. The close test holds a page containing the previous
idle, acknowledges the new prompt first and delays its running update.

The [read-only live test](../tests/Gorynych.Tests/ClientV2FaceTests.NativeHistoryLive.cs)
uses previous isolated sessions. Two Claude and two Codex sessions were opened
twice each, with an exclusively locked copy of the old journal and with no
journal. All 16 client reads matched the corresponding native transcript.
Each pair used one upstream resume and no input. On Codex one reader received
17 frames and the joining reader 15 because current session information was
coalesced. The resulting fields matched. One Claude session still lacked an
earlier acknowledged user ID on both native reads.

The [live input test](../tests/Gorynych.Tests/ClientV2FaceTests.NativeSessionLive.cs)
requires `GORYNYCH_LIVE=1`, `GORYNYCH_LIVE_NATIVE_SESSION=1` and the selected
adapter entry (`GORYNYCH_CODEX_DIALOGUE_ENTRY` or
`GORYNYCH_CLAUDE_PROCESSING_ENTRY`). It creates a new test session and makes
two real model requests. A second client joins the first opening after the
first turn. The two clients submit the same text once each, then two fresh
conductor and host pairs read the root with only its address and working
folder. Compare the reduced text, roles and IDs with the stream observed
before compatibility conversion. Compare the two accepted user IDs across
all openings. Assistant IDs are checked against the source of each opening.

| Successful isolated run | Live prompts | Upstream resumes on the three openings | User IDs / messages per client |
| --- | ---: | --- | --- |
| Claude ACP, Haiku | 2 | 0 / 1 / 1 | 2 / 4 |
| Codex ACP, gpt-5.6-luna with low reasoning effort | 2 | 0 / 1 / 1 | 2 / 4 |

After shutdown all six service directories had one catalog entry with the
host reference, ordinary database bookkeeping, no transcript journal and
no prompt receipt files. A separate Codex attempt with a model absent
from the local model list produced no stored assistant answer. The test
checks the actual terminal reason before it checks the binding at idle.

### Two clients on long recordings

[NativeFollowRecordedOpen](../tests/Gorynych.Tests/ClientV2FaceTests.NativeFollowRecorded.cs)
uses `resume.jsonl` from each stopped test session. Set `GORYNYCH_BENCH_CLAUDE`
and `GORYNYCH_BENCH_CODEX` to those directories. This test has no live
adapter. It encodes the plain user and assistant text before the clock starts,
omitting entire messages that carry attachments. The byte pipe, v2 adapter
projection, adapter host, conductor and two concurrent ACP clients run in the
test process. Each sample starts with a fresh service directory. Both clients
must receive every text update in order, exactly one marker, current idle
and exactly one additional live update. The adapter receives one resume.

Medians below are milliseconds from starting the two requests. Each timing
uses the later client. Release, `DOTNET_PROCESSOR_COUNT=8`,
`DOTNET_TieredCompilation=0`, `GORYNYCH_BENCH_ROUNDS=12`, one warmup excluded.
The source bytes include the marker and initial idle. Per-reader bytes cover
the replay through the marker. Times exclude CLI startup, network access,
model inference and GUI rendering.

| Source | Messages | Upstream bytes | Bytes per reader | Both have text | Both have marker | Both have result |
| --- | ---: | ---: | ---: | ---: | ---: | ---: |
| Claude | 963 | 1,582,311 | 1,582,153 | 110.08 | 138.68 | 138.80 |
| Codex | 1,751 | 2,162,745 | 2,162,587 | 157.73 | 204.41 | 204.59 |

Both results arrived within 126–176 ms on the Claude recording and 187–254 ms
on Codex. The complete mixed recordings (9,225,783 and 41,121,703 bytes)
are separate negative controls. Each includes tool output. Both opens
failed without a client frame or an active subscription. A text-only result
on those inputs would conceal part of the retained transcript.

### Scope of the evidence

The live probes cover clean completed turns on short sessions. The experiment does not
establish survival of an abrupt stop, complete coverage of a native archive,
support for arbitrary content, per-key ownership after migration, or a
seamless transition across a lost live cursor. The pilot remains off.
The next integration decision concerns the content and operations a selected
pilot session can safely support.
