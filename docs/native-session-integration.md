# Native sessions in the conductor (#207)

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
| That shared existing root and `ReplayNativeWorkForTests` | Replay tools, terminals, compactions, images and declared child sessions. Still read-only. |
| That work reader and `NativeContinueAdapterForTests` matching the catalog entry | An active direct v2 subscriber can send one unkeyed text block to the root. |
| `NativeNewAdapterForTests` and `FollowNativeHistoryForTests` | One creation in an isolated conductor. Plain unkeyed text input is allowed on the created opening. |
| That creation with `ReplayNativeWorkForTests` | Allow the same kinds of work as on an existing root once creation has identified the owner. |
| That creation with `NativePromptKeysForTests` | [Delegate keys to the adapter](native-session-keys.md) on the same live opening using the dedicated host's private RPC. |

The single-creation profiles above dedicate one conductor to the new
root. The [multi-session pilot](native-pilot.md#creating-a-tab) can create
a tab beside existing dialogs. In every profile, knowing the ID during
creation grants no access. Wait for the creator's successful response
and activation before joining.
No setting is written to a real service or an agent.
The [isolated process test](native-process-integration.md) exercises the
bridge, service and adapter host as separate executables. It also checks
the catalog and the absence of a local transcript after reopening.
The [Zed checks](native-gui-integration.md) cover the visible state, approval
cards, independent background output and client reconnection.

## From opening to live output

This section describes the original snapshot experiment. The multi-session
[pilot](native-streaming.md) uses a bounded transfer buffer and starts
sending pages before the upstream response. The cumulative snapshot limits
below apply only to the earlier profiles.

1. [Conductor.NativeHistory.cs](../src/Gorynych.Service/Conductor.NativeHistory.cs)
   admits an existing session only with `replayFrom: { "type": "start" }`.
   A client position in a local journal has no meaning here. The first client
   triggers one adapter resume. A returning conductor needs a fresh opening
   even when the adapter host survived. A second client on the same opening
   joins the in-memory stream. Concurrent opens on the same client cannot
   install a second subscription.
2. [NativeIngress.Follow.cs](../src/Gorynych.Service/NativeIngress.Follow.cs)
   retains the selected opening independently of the shorter live ring.
   Freeze the first pull's upper position on the ordered RPC reader when
   the adapter answers. The next live update cannot repair a missing current
   state or a missing child marker. Later pulls also fix their upper position
   once. Pages carry up to 256 rows with a 512 KiB target, allowing one
   larger retained row by itself. Other roots
   can advance the position without adding a row. The opening queue and the
   shared projection each have a 65,536-row and 64 MiB payload limit. These
   are separate limits on serialized data. They do not measure total process
   memory. The opening queue releases rows as it serves them. If a reader
   rejects a page, release the unread pages using the original root, connection
   and start position. A later opening has a different start even on the same
   connection. Cleanup runs outside the feed and route locks. If the host
   cannot receive it, the bounded queue may survive until another opening,
   a reset or the host forgetting that session.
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
   A malformed replay, unknown root state, unsupported block, tool, child or
   background task stops the text reader.
5. [SessionFeed.NativeFollow.cs](../src/Gorynych.Service/SessionFeed.NativeFollow.cs)
   registers a reader before downstream output. Its initial replay ends with one
   `replay_complete` per session. Current state follows its own marker.
   For a joining client, combine session information and usage fields, including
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

## Work and child sessions

The [optional work reader](../src/Gorynych.Service/NativeTranscript.Work.cs)
is limited to an explicitly selected existing root. It accepts ACP text and
image blocks, tool output with text, images, diffs, terminal references or
direct child references, terminal output and compaction summaries. Tool
`rawInput` and `rawOutput` pass through as opaque values. Check terminal
references against preceding declarations in the same session. Preserve
IDs and the order of every update. Withhold terminal, child and tool controls
that the conductor cannot route. Drop `cursor_update` because fork is unavailable.
A first live append is delivered as received. For a later replay, emit
the [required empty field](https://agentclientprotocol.com/protocol/v2/session-setup)
when the original append started a previously unseen entity.

The parent announces a child before either its first update or a reference
from a tool. An address consists of the root on this opening and the target
session. Bind each child to one parent. Require a real replay marker for every
announced child, including an empty one, by the adapter response. The parent
and children may finish in either order. The first client sees the source
order. A later client sees history, then the original markers and current
state per address. The same ID can name independent entities in different
sessions. A historical child state cannot become the current state. Preserve
a reported `unknown` for a child. Only the root's state controls foreground
completion on the root.

Keep both observed views of a [session message](https://agentclientprotocol.com/protocol/v2/prompt-lifecycle)
with their independent IDs. Validate the participant addresses and retain
explicit references. A one-sided view is valid. Never generate its counterpart
or infer receipt from a link. The bridge observes the native child updates
before conversion and suppresses their independent compatibility projections
for this opening. Otherwise the conductor could mistake a projected child
for a top-level conversation and create a separate journal.

The [child replay rule](https://agentclientprotocol.com/protocol/v2/subagents)
depends on the individual reader's response. A child announced after the
parent marker but before the adapter's resume response still needs a real
marker from the adapter. Classify that boundary on the ordered RPC reader.
After that response a new child starts live. Connected clients see its
announcement and live updates without another replay. A reader joining
later sees the association before the child's history, one marker for that
history and current state after the appropriate parent or child marker.
If the child first appears in the live part of an in-progress client resume,
that client gets an empty child replay before the child's live rows.
No child gets a separate subscription or input rights. An overlay cannot
supply an absent upstream history, answer or state.

The [background validator](../src/Gorynych.Service/NativeTranscript.Background.cs)
accepts [background lists](https://agentclientprotocol.com/protocol/v2/prompt-lifecycle)
while the foreground runs or waits for user action. The work reader
accepts `requires_action` on the root. The adapter reports that transition
independently of a permission request. A pending question alone cannot
imply a blocked foreground or a state change on reply.

Check terminal, tool and direct child references against earlier declarations
in that session. Preserve opaque work during an active foreground. Removal
can mean a move into the foreground. It supplies no exit or tool result.

A live parent can list a child before sending its state mirror. When
replaying to another reader the current mirror must precede the snapshot
that lists that child. A previous idle with an explicit empty background
cannot describe new work. A terminal can also finish just before the list
is updated. In these windows refuse a new snapshot before its first frame
and keep the existing streams running. When a nonempty list arrives while
a reader writes its initial replay, deliver that list and the remaining
suffix as live after the response. A missing list following a nonempty one
cannot establish quiescence.

The root can finish its foreground turn with a nonempty list of direct
subagents, unfinished tools and terminals. Keep the listed IDs even if
a child's current state is
`unknown` or a tool named `closeAgent` just finished. In an opening the
parent must have supplied a current mirror before listing the child.
A historical state, a removed mirror or a later update cannot justify that
snapshot. During live output an early list can still precede its mirror.
An idle list containing opaque work, an idle child's own nonempty list
and a child asking for permission remain outside this experiment.

A validated nonempty list or an active root foreground holds the route
once, even when both apply. As long as that work or a question is pending,
the bounded reader continues to pull when the last connection drops.
Another client can join the same opening, including a pending approval.
A shared `session/close` cannot stop background work behind another watcher.
A successful native close by the last client can retire the route.

An explicit empty list clears only that owner's background hold. Once the
root is idle with no work, readers or questions left, stop pulling.
An unreadable interval while work is active keeps the route pinned until
invalidation. No client can begin a competing replay. Invalidation retires
only that route's hold. It proves no child outcome. These holds live only in
this process.

## New sessions and input

[Conductor.NativeSession.cs](../src/Gorynych.Service/Conductor.NativeSession.cs)
samples the connection and position before `session/new` on an isolated host.
After the actual session ID arrives, read the retained interval for that root.
This includes early updates from before the response. A collision, a lost
interval or another route fails the opening. The first client receives no
replay marker for creation. Activate only after the successful response.
A joining reader needs an actual current state before its resume can succeed.
Reject child traffic before the initial creation has been validated. After
that point a joining reader gets one replay marker per address, including
the root. The creator receives the child's live events without those markers.

In `new` and `new-keys`, the last active reader's departure retires
the grant for both keyed and unkeyed input. A pending reader or a job
keeping the stream alive cannot renew it. In `pilot`, a published tab
belongs to the selection. Its [next active reader](native-pilot.md#replacing-the-last-reader)
can submit plain text if the adapter permits input. No profile restores
key authority from a replay.

An existing session can also accept a plain text prompt when the test
explicitly selects that root and adapter. The caller must be an active reader
on that opening. Capture the reader before waiting for a turn. Closing and
resuming on the same RPC changes the reader and invalidates a queued request.
Refresh the existing stream after acquiring the turn and recheck the reader,
route and cancellation when writing the request to the host.

The [private host page](../src/Gorynych.Service/Hosts/NativeHostRead.Follow.cs)
advertises `guardPrompt: true` inside `_meta["gorynych/nativeRead"]`. Older
hosts can still serve history. To authorize a write the conductor sends the
root, connection and position of the validated read under that same private
key. The [host projection](../src/Gorynych.Service/UpstreamV2Connection.Prompt.cs)
removes the key and checks the retained interval at the adapter RPC write
gate. No network or storage calls run in the check. A lost interval, a new
connection, a forget or another opening of this root prevents dispatch even
when the change notification is delayed. Retained live updates and unrelated
sessions can advance the position. The check consumes no page or notification.
A frame already admitted can finish. This guard applies to both creation and
continuation in the experiment.

For one unkeyed text block, the host reuses its adapter insertion response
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
* By default, reject a keyed submission before lookup, reservation or refresh.
  Preserve old receipts even if the visible transcript uses different IDs.
  Commands, Steer, application mail and other content types are outside
  this prompt experiment. The [isolated process tests](native-steering.md)
  handle corrections through a separately negotiated method.

The catalog keeps the new root and its location. The experiment neither
journals messages nor stores a second message ID, provisional title or new
receipt. It does not repair or delete old files. During a restart a fresh
history can legitimately differ from the last view, including the loss of
an acknowledged user input. Report what the adapter can return.

## Verification

Run the offline controls from the repository root with

```powershell
dotnet test --project tests/Gorynych.Tests -c Release --filter "FullyQualifiedName~NativeFollow|FullyQualifiedName~ClientV2FaceTests.NativeSession|FullyQualifiedName~ClientV2FaceTests.NativeHistory|FullyQualifiedName~NativeContinuation"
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

### Continuing an external conversation

The [external tool test](../tests/Gorynych.Tests/ClientV2FaceTests.NativeContinuationLive.cs)
starts with a direct ACP v2 client outside the conductor. That client creates
a disposable session, sends a plain question and waits for the answer.
Only then does the test place a new random word in a file under the temporary
working directory. Start a fresh service with the session ID, adapter and
working directory. Two clients open the same history. The second asks the
agent to read that file and report the word. Start another service and host
with the same address and no transcript. Two clients read the result.

Run one adapter at a time with `GORYNYCH_LIVE=1`, the entry variable above
and `GORYNYCH_LIVE_NATIVE_CONTINUATION` set to the exact adapter name
(`claude-acp` or `codex-acp`). Each run creates a new native test session and
makes two model requests. The second question does not contain the word.
No permission request is approved by the fixture. The input, both ACP
clients and the adapter's own updates are checked on each opening.

| External session | Messages per reader, live / cold | Tool updates per reader, live / cold | Service prompts, live / cold |
| --- | ---: | ---: | ---: |
| Claude ACP, Haiku | 4 / 4 | 3 / 2 | 1 / 0 |
| Codex ACP, gpt-5.6-luna with low reasoning effort | 5 / 5 | 2 / 2 | 1 / 0 |

Each service opened the adapter once. The order, roles, IDs and text of all
messages survived the clean reopen in these two samples. The completed
read kept its ID, status, content and output. Claude combined patches on
replay. Codex already reported completion on the first replay patch and
also supplied `rawInput`. The clients matched the adapter on each visit.
Neither service wrote a journal or prompt receipt. Point
`GORYNYCH_RECORDED_CLAUDE_CONTINUATION` or
`GORYNYCH_RECORDED_CODEX_CONTINUATION` at the corresponding evidence
directory to repeat the comparison offline.

[Admission tests](../tests/Gorynych.Tests/ClientV2FaceTests.NativeContinuationAdmission.cs)
hold the creator's response during preparation and writing. A second client
must fail to open before the response, then succeed without an extra resume.
Other controls delay the change notification and move the native stream
after the last page or after forwarding to the host. A forget, same-ID
reopen or eviction must cause zero upstream prompts. Retained traffic and
changes to a different root each allow one. Missing, disabled and mistyped
host support keep the reader usable and prevent sending.

[Existing-session controls](../tests/Gorynych.Tests/ClientV2FaceTests.NativeContinuation.cs)
send identical text from both clients, on either side of the upstream echo.
They also hold an input across close and reopen on the same pair of RPCs,
and compare the old journal and receipt file byte for byte.

### Live child traffic from recordings

The [recorded turn test](../tests/Gorynych.Tests/ClientV2FaceTests.NativeContinuationRecorded.cs)
uses earlier isolated model runs with a real built-in child. Set
`GORYNYCH_RECORDED_CLAUDE_TURN` or `GORYNYCH_RECORDED_CODEX_TURN` to a
directory with `manifest.json`, `wire-0.jsonl` and `source-0.jsonl`.
Only the preceding empty resume is synthetic. Play the original addresses,
patches and prompt reply boundary through an in-process adapter host.
Check every live frame against the independently captured pre-projection
stream, allowing removal of unsupported controls. A third client joins
afterwards and checks the routed history. This does not start a child.

| Recording | Live frames on each of two clients | Frames on the joining client | Prompt requests to the scripted adapter |
| --- | ---: | ---: | ---: |
| Claude ACP | 23 | 18 | 1 |
| Codex ACP | 54 | 45 | 1 |

[Tree cases](../tests/Gorynych.Tests/ClientV2FaceTests.NativeContinuationTree.cs)
place a nested child before, during and after a client's replay. The
[background cases](../tests/Gorynych.Tests/ClientV2FaceTests.NativeContinuationBackground.cs)
also reuse a previously idle child in another turn, check the gap between a
terminal outcome and list removal, and reject a malformed reference. No
client can address a child as a new root.

### Continuing a real external session with one child

[NativeContinuationExternalChildLive](../tests/Gorynych.Tests/ClientV2FaceTests.NativeContinuationChildLive.cs)
starts with a short turn outside the service. Two direct v2 clients open the
same root. The second asks for one built-in child to return a random word.
A third reader joins after the parent's reply. The cold pass starts a new
service and adapter with the original working directory and no submission
permission. Each pass makes one upstream `session/resume` for all three clients.
Only the first pass can call `session/prompt`. No local transcript is needed.

[The independent checks](../tests/Gorynych.Tests/ClientV2FaceTests.NativeContinuationChildChecks.cs)
compare each live frame from the first user update or running state, whichever
comes first. Allow removal of unsupported controls. For a joining client
check the replay marker on each address and account for the initial empty
body before replaying a first append. Compare ordered text, kinds, IDs,
sender and recipient addresses and both message references across openings.
Replayed tool updates and current state can differ from the live view.

| Installed adapter | Source frames including opening | Live frames per existing client | Frames on join | Messages across both addresses | Cold source frames |
| --- | ---: | ---: | ---: | ---: | ---: |
| Claude ACP 0.119.2-gorynych.2, Haiku | 32 | 24 | 23 | 8 | 22 |
| Codex ACP 2.17.0-gorynych.1, Luna | 52 | 41 on recorded replay | 36 on recorded replay | 7 | 28 |

Claude delivered the answer to both clients, the joining reader and three
cold readers. Its child replied through a session message. On Codex, both
clients received the word before the original reader rejected the final
parent state. After `closeAgent`, Codex had reported the child as `unknown`
and kept its ID in the foreground idle's background list. Replaying all
52 source frames through the revised reader gave both clients the whole
turn and let a third join. This used a scripted reply boundary. No second
child was requested. A separate real cold resume gave all three readers
the same seven messages, including the child's answer. The adapter now
reported an empty parent list and an unknown child. Both cold checks made
zero submissions. These observations cover two completed tasks.

Run the live fixture only with explicit permission for the model calls.
Set `GORYNYCH_LIVE=1`, `GORYNYCH_LIVE_NATIVE_CHILD` to the adapter name
and the matching `GORYNYCH_CLAUDE_PROCESSING_ENTRY` or
`GORYNYCH_CODEX_DIALOGUE_ENTRY`. For an existing recording, select only
`NativeContinuationExternalChildColdReadOnly` with `GORYNYCH_LIVE=1`, the
entry, `GORYNYCH_COLD_CHILD_ADAPTER` and `GORYNYCH_COLD_CHILD_RECORDING`
(the test directory name under `gorynych-tests` in the temp folder).
It writes a separate result directory.

For offline checks, use `CLAUDE` or `CODEX` for `<AGENT>` below.

* `GORYNYCH_RECORDED_<AGENT>_CHILD_SOURCE` points to the original
  `manifest.json` and `native-1.jsonl` directory. Replay these updates with a
  scripted adapter even if the original client output was incomplete.
* `GORYNYCH_RECORDED_<AGENT>_CHILD_COLD` adds a directory containing pass
  two. Compare the recorded source with that cold pass and all three readers.
* `GORYNYCH_RECORDED_<AGENT>_CHILD_CONTINUATION` checks a single directory
  with both complete passes, including the original clients' live output.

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
are separate negative controls for text-only mode. Both opens failed
without a client frame or an active subscription. A text-only result
on those inputs would conceal part of the retained transcript.

### Mixed histories and routed replay

[NativeFollowRecordedWork](../tests/Gorynych.Tests/ClientV2FaceTests.NativeFollowRecordedWork.cs)
feeds the entire recording back through the test host with the original
session ID from `session-id`. Compare every history update on both clients
with the recorded input, accounting only for hidden controls, history-only
child state and omitted fork cursors. Check the final session information,
markers, current state and a later live row separately. Count only the root
history updates in the table. Serialized bytes use the test wire encoding,
so they differ from the length of the files.

| Input | Upstream bytes | Root updates per client | Both replies, median ms | Range ms |
| --- | ---: | ---: | ---: | ---: |
| Claude recording | 8,631,324 | 7,254 | 523.54 | 474–560 |
| Codex recording, missing child markers | — | 0 | refused | — |
| Codex with four simulated empty child histories | 40,447,872 | 16,442 | 1,530.50 | 1,464–1,593 |

The positive cases used `GORYNYCH_BENCH_WORK_ROUNDS=12` and the same Release
configuration as the text measurements. The Claude recording includes a
user image, ten tool images, 925 terminals and six compactions. The Codex
recording includes 3,798 terminals, 313 diff blocks and 18 compactions.
It retains the parent announcements of four children and 11 outgoing message
updates, but only one marker. The negative control must fail before the first
downstream frame. In the throughput control only the **test source** adds the
four missing markers. This measures a large payload and says nothing about
the contents of the actual children's histories.

[NativeFollowRecordedTree](../tests/Gorynych.Tests/ClientV2FaceTests.NativeFollowRecordedTree.cs)
uses separate captures with all addresses. Set `GORYNYCH_RECORDED_CLAUDE_TREE`
and `GORYNYCH_RECORDED_CODEX_TREE` to the corresponding stopped test directories.
`wire-1.jsonl` places each update on the correct side of the response.
`source-1.jsonl` supplies the independently captured ingress with history
and owner fields. The child marker comes first on Claude and last on Codex.
The final two Codex state reports arrive after the upstream response.

[NativeFollowTreeLiveReadOnly](../tests/Gorynych.Tests/ClientV2FaceTests.NativeFollowTreeLive.cs)
also needs the test `manifest.json`, adapter entries, `GORYNYCH_LIVE=1`
and `GORYNYCH_LIVE_NATIVE_TREE_READ=1`. Reopen the completed test sessions
through the installed adapters, one cold service per root and two clients.
Each adapter received one resume, zero prompts and zero steering requests.
Both clients matched all the directed views and IDs of that opening. Neither
service created a journal for either participant or a separate catalog record
for the child.

| Adapter | Parent history | Child history | Markers per reader | Current parent / child |
| --- | ---: | ---: | ---: | --- |
| Claude ACP | 8 | 2 | 2 | idle / idle |
| Codex ACP | 12 | 3 | 2 | idle / unknown |

[Scripted tree cases](../tests/Gorynych.Tests/ClientV2FaceTests.NativeFollowTree.cs)
exercise an explicitly empty grandchild, interleaved replay and live traffic,
reused message IDs and attachment of a second client. Closing that client
via `session/close` waits for the parent's idle even if a child's idle
arrives later than the parent's running state. Negative cases cover changed
parents, cycles, wrong addresses, missing or late markers, cross-session
references and a missing root snapshot. A failed upstream reopen restores
the previous choice of compatibility projection.

### Scope of the evidence

The live probes cover clean completed turns on short sessions. The experiment does not
establish survival of an abrupt stop, complete coverage of a native archive,
support for arbitrary content, per-key ownership after migration, or a
seamless transition across a lost live cursor. The pilot remains off.
The GUI checks use scripted approvals and terminal output. Before a pilot,
verify those flows against real upstream work and test recovery after host
loss. Verify the owner of every submission kind on the chosen route.
