# Native steering in the isolated pilot

This is a test of a user correction and an explicitly authorized peer
letter during an existing foreground turn. It runs on disposable pipes
and workspaces. The installed service, production mail and adapter
selection are unchanged.

## Wire and admission

The [ACP v2 prompt lifecycle](https://agentclientprotocol.com/protocol/v2/prompt-lifecycle)
lets a busy agent decide when to handle another ordinary prompt. A
correction here must join the running turn. The pilot uses the existing
[Steer extension](steering.md) with
[`_meta` capability negotiation](https://agentclientprotocol.com/protocol/v2/extensibility).
It accepts one nonempty plain text block, no leading slash command and no
idempotency key. A request to a writable root looks like this.

```json
{
  "method": "_session/steering",
  "params": {
    "sessionId": "selected-root",
    "prompt": [{"type":"text","text":"update 207"}],
    "_meta": {"steering":{"idleBehavior":"promptRequired"}}
  }
}
```

* Both the declared adapter and the attached session must support
  steering. A client sees `_meta.gorynych/steering` on new or resume.
  A selected viewer has no grant. A held tab, its reader, the current
  connection and the activity interval are checked at submission. The
  adapter host checks the native cursor and the turn again when writing.
  The caller cannot supply those guards or choose the native message ID.
  The tests delay the command between those checks. Two snapshots of a
  running turn can still admit the correction. An intervening idle or
  read-only update blocks it, even when the last state is running again.
  If a second reader cancels a replay, the first reader still observes
  any restriction returned in the adapter's late answer.
* Known idle returns `promptRequired` with `noRunningTurn`. Only the
  caller may decide to start a separate prompt. A pending question or
  uncertain activity does not authorize an insertion. Other tabs can
  keep receiving updates while an insertion is outstanding.
* The isolated host asks for `gorynych/steeringMessageId` in
  `capabilities._meta` on initialize. The adapter confirms it in
  `_meta` and returns the input ID in the same field on an
  `injected` reply. A missing capability disables steering for that
  session. The original turn owns its cancellation and completion.
* An ID can be assigned before the agent consumes the input. The service
  waits for both the reply and a live user message with the same ID,
  addressed to the root and matching the complete text. Either can
  arrive first. The evidence can be a whole message or text chunks with
  an optional empty header. The proof window begins at dispatch and
  ends with the original turn. Each attempt tracks offsets for up to
  32 candidate IDs. A conflicting response, missing evidence or a lost
  connection leaves uncertainty. No automatic replay of the request.
* Concurrent requests can have identical text. A confirmed ID can settle
  only one outstanding request. With two IDs, both succeed even if the
  second request gets the first reply. When the adapter returns a single
  ID twice, one result remains uncertain. If the caller leaves before or
  after the adapter reply, a second reader can still see the correction
  and the original terminal. Losing that caller sends no session cancel.
* `gorynych/steeringEcho` tells the editor to expect the adapter's own
  user message. The service adds no synthetic input to the stream or
  durable receipt. It strips private correlation metadata from native
  updates. A client that also negotiates the ID extension can read the
  confirmed ID from the result. Plain editor requests get the usual
  `injected` outcome. On a missing response the bridge cannot use a
  textual match as a receipt.

## Steered mail

The [separate coordinator](native-peer-tools.md) admits one exact
message and its reply. The MCP `message_id` identifies the letter.
The adapter's `messageId` identifies one insertion of its complete
envelope. A successful tool call stores the letter in the coordinator.
It alone does not establish that an agent received the envelope.

The direct ACP client checks the selected machine, adapter, root and
reader and waits for replay completion, the opening response and a
running state with no background work. It checks again around the
durable claim. A new input or loss of the opening withdraws permission.
An idle queue worker cannot silently take a steered item. Only plain
letters can use this path. Assignment and report notices keep their
existing delivery rules.

After interruption, a stored native ID and the exact envelope in the
addressed replay can finish the claim. An attempted letter with no ID
stays uncertain even if its text appears in history. Never send the
letter a second time to discover whether the first attempt landed.

After [streaming](native-streaming.md) has released the beginning of a
long history, a new reader needs an idle replay from the adapter. A
running turn must not be reloaded for a mail client. Instead the test
supervisor can attach an observer while the recipient is idle. It must
see the next foreground turn and a fresh user input. An explicit grant
binds the letter to that exact input ID, address, store and connection.
A competing input, cancellation or turn boundary ends the opportunity.
A later turn requires fresh authorization, even on the same connection.

That observer checks [subagent replay](https://agentclientprotocol.com/protocol/v2/subagents)
by address. Each announced child needs its own replay marker. A quiet
child can have an `idle` or `unknown` snapshot without listed work. Neither
state establishes the root's readiness. Only the root's own idle state,
new input ID and running turn can authorize the letter. A child can
have an input with the same ID as the next root message. It neither
consumes the ID in the root nor confirms delivery there. Later child
activity revokes the observer's permission.

The scripted cases cover two enrolled existing roots on one pilot host.
They exercise a linked reply through both active Steer and idle delivery.
Another case holds the recipient's `list_agents` tool call open until
the sender's authorized `send_message` reaches the adapter. This pair
uses two fresh unkeyed `new` profiles with per-session MCP servers.
A direct client explicitly negotiating IDs on the original opening can
steer. A new host cannot recreate that permission by resuming history.
In this case the reply wakes the idle sender through one ordinary prompt.
The two services never share a queue database with their runtimes.

The six `NativeProcessPilotSteerCannotBorrowThePilotGrant` cases hold
a writable turn open on each adapter profile. Both clients try to
steer it. On `new`, the creator did not negotiate IDs and the joining
bridge requested them. On `continue` and `new-keys`, both requested IDs.
Each trace has one prompt, one explicit cancel and no Steer at the
adapter.

## Editor check

Run in a Release checkout with the scripted adapter and service built.

```powershell
python -B research/probes/windows/native_pilot.py --steer
python -B research/probes/windows/native_gui.py --adapter claude-acp --pilot steer --open
```

The first command tests both adapter profiles over the bridge command
without opening a window. The second opens a disposable Zed profile.
Stay in restricted mode and open Amber. Send `start 207`, then queue
`update 207` during that turn and select Steer once. Look for each input
once and a reply containing `received` plus the second input ID. Close
the test window. Run the printed `native_pilot.py --steer --check`
command for the recorded directory. It verifies adapter calls and
records independently of what the editor displayed.

### Manual run on Windows

On 30 December 2026 the installed Zed Gorynych opened a disposable
profile at `e9952a5e` in Restricted Mode. The operator selected Amber
and used the **Steer** button on the second input. The window showed
`start 207` and `update 207` exactly once each, then `received` with
the complete ID of the second input. The independent log check found
one prompt, one `_session/steering` and one answer on that same root.
There was no second turn or cancellation. The Claude ACP test double
returned its ACK before the input echo. This checks the editor UI
without a model call or any change to the installed editor profile.

## Reopening after a correction

When a long history no longer fits in the shared opening, a second
reader needs another replay from the adapter. During a foreground turn
that request fails before it reaches the adapter. After a correction,
the first reader can see the transition from running to idle before
the host's private turn result arrives at the conductor.

The [ordering test](../tests/Gorynych.Tests/ClientV2FaceTests.NativeSteeringBoundary.cs)
holds back just that result. The second reader waits for the prompt
whose end the first reader saw, then the service checks the current
route and activity again. The wait is cancellable. Closing that request
does not cancel the original prompt. A new foreground blocks the replay.
An idle snapshot before the prompt starts cannot trigger the wait, even
with a stop reason. Once the turn has started, the transition to idle
is sufficient even if the adapter omits the stop reason.

## Two bridges on one service

The [startup and recovery tests](../tests/Gorynych.Tests/ClientV2FaceTests.NativeProcessRecordedSteering.cs)
exercise concurrent cold starts, graceful restarts and crashes. They
also cover withdrawal of the first launch claim before a service starts.
Each pair of clients must connect to one process and share one adapter
host. At shutdown the test counts actual launches and checks that the
pipe stays closed.

Previously two bridges could start separate processes and both connect
to the first. The second process waited for the service lock. A shutdown
within 15 seconds let that process take over after both clients left.
Checking only the restored histories missed the extra process.

Only the isolated `pilot` bridge coordinates startup. It claims the
launch, checks the pipe once more and holds the claim until the service
answers or the attempt fails. Other bridges can connect while waiting.
The claim uses a per-user named mutex handle on Windows and a separate
file lock in the protected data folder on Unix. Neither is the service
instance lock. Use the same private pipe, directory and selection on
both bridges.

The Windows stand reproduced the extra service in all six original
cases. After the fix, four cold starts, four restarts and two recorded
history tests each observed one bridge launch and a closed pipe after
shutdown. For the restart cases this count excludes the initial service,
which the test starts directly. The managed copy without SQLite also
passed all eight scripted cases.

## Two tabs on one bridge

[The recovery test](../tests/Gorynych.Tests/ClientV2FaceTests.NativeProcessSteeringRestore.cs)
opens Amber and Blue with 520 additional messages per tab. Their old
message IDs overlap. The bridge restores both selected writers after
a graceful service restart or a crash. The test compares every seeded
message and ID in each tab with its original replay. Reopening sends
no input.

Set `GORYNYCH_TEST_STREAM_RECONNECT_SLOW=1` for
`NativeProcessPilotSteerRestoresBothTabs` to queue a second tab for
longer than a minute. Each root then has 2,048 additional messages of
1,792 bytes each, with different bodies on the two roots. The client
slows down the first 600 updates after reconnection. While the first
tab is making progress, both tabs share the recovery timeout on that
bridge. Before this change all four cases timed out before either tab
could accept an input. Across managed Release and Native AOT on Windows,
the second tab began replay 74.3 to 74.6 seconds after the first. All
eight cases recovered both histories before sending the two prompts.

The same editor connection then starts both turns with identical text.
Both adapters in this scripted test assign `input-2` within each root.
Correct Blue first, then Amber. Blue must finish without ending Amber's
turn. Each tab gets one fresh input and one matching answer. The bridge
uses its normal echo behavior without requesting IDs in its replies.

[The idle test](../tests/Gorynych.Tests/ClientV2FaceTests.NativeProcessSteeringIdle.cs)
keeps one foreground turn running on the bridge while a direct reader
leaves the neighboring tab. The normal ten-minute timer must close only
the abandoned tab. The same text then reaches the active turn as a
correction with its own ID. The adapter log must contain two resumes,
one prompt, one close, one Steer and no cancellation.

Set `GORYNYCH_TEST_NATIVE_IDLE=1` for this test alone. Optionally point
`GORYNYCH_TEST_NATIVE_EXE` to an isolated Native AOT service binary.
Both adapter profiles use local test doubles.

```powershell
dotnet test --project tests/Gorynych.Tests -c Release --filter 'FullyQualifiedName~NativeProcessPilotSteerAfterNeighborUnload'
```

On Windows, all four restart cases passed both on a managed service
without `e_sqlite3.dll` and on Native AOT. On the managed copy the
observer saw the idle close after 600.55 s for Codex and 600.54 s for
Claude. On Native AOT it observed 600.05 s and 600.02 s respectively.
Each trace used one adapter process and distinct IDs for the identical
initial text and correction.

## Reproduction

```powershell
dotnet test --project tests/Gorynych.Tests -c Release --filter 'FullyQualifiedName~NativePilotSteer|FullyQualifiedName~NativeProcessPilotSteer|FullyQualifiedName~NativeProcessMailboxSteer|FullyQualifiedName~NativeProcessPeersSteer'
python -B research/probes/windows/native_isolation.py
```

The [isolation probe](native-mailbox-client.md) runs transport before
mail, with SQLite removed from the runtime copy. Live cases are separate
and require explicit opt-in. Set `GORYNYCH_LIVE=1` and the absolute paths
`GORYNYCH_CLAUDE_PROCESSING_ENTRY` and `GORYNYCH_CODEX_DIALOGUE_ENTRY`
to the adapter entry modules with the negotiated ID extension. The
released Claude build used for the initial pilot lacks that extension.
Use a separate local build for the test.

* `NativeProcessPilotUserCorrectionLive` selects one adapter with
  `GORYNYCH_LIVE_STEERING_USER` (`codex-acp` or `claude-acp`). A user
  on the editor bridge sends a correction with a fresh code during a
  model response. A direct observer checks the answer. Two fresh readers
  then verify the exact input IDs, bodies and answer after host replacement.
* `NativeProcessPeersSteeringLive` uses `GORYNYCH_LIVE_STEERING_PAIR`
  to select the sender. The recipient runs the other adapter. Each
  test creates a fresh pair. It checks one tool-assisted exchange,
  direct and bridged replay of both roots, and the absence of resends.

These tests exercise model calls on new sessions. Never aim them at an
existing working conversation.

## Live control on Windows

A separate run used Codex ACP 2.17.0-gorynych.1 and a local build
of Claude ACP 0.119.2-gorynych.2 with the negotiated input ID patch
(`276c49c`). No installed package was replaced. These six disposable
roots used the same user and workspace permissions as the adapters.
The editor tests here used its stdio bridge command without a GUI.

| Check | Input at the adapter | Evidence |
| --- | --- | --- |
| User to Codex | 1 prompt, 1 Steer | Both inputs before the first answer, then the requested code |
| User to Claude Haiku | 1 prompt, 1 Steer | Partial answer, user correction, then the requested code |
| Codex to Haiku | 2 prompts at the sender, 1 prompt and 1 Steer at the recipient | One reply referencing the letter woke the idle sender |
| Haiku to Codex | Same counts in the reverse direction | Both agents returned the new code |

For every root a replacement host handled one native resume for two
readers, with no additional prompt, Steer or cancel. An independent
[trace check](../research/probes/windows/native_steer_trace.py) compared
the adapter calls, ACKs, exact user and assistant messages and IDs,
paired MCP tool results and replay ordering. It rejected six altered
copies of each user trace and eight of each pair. The runner prints
the private directories for this offline check.

```powershell
python -B research/probes/windows/native_steer_trace.py $user --check-guards
python -B research/probes/windows/native_steer_trace.py $sender $recipient --check-guards
```

This checks the two adapters on newly established connections. The
existing-root test uses an explicit supervisor and scripted adapters.
It does not install a peer server into an existing native conversation,
reconnect an old tool lease or transfer authority from another profile.

For an existing conversation, opening history again can change its
tools. The pilot sends an empty `mcpServers` list on a fresh resume
(`Conductor.NativeRelay.cs`). In Claude ACP `276c49c`, resuming the
active session calls `setMcpServers` with the new list. Codex ACP
`8128d32` treats an old or new nonempty list as a refresh, even when
the entries are identical. It refuses that refresh during a turn,
an outstanding subagent operation or another pending open. Before
testing peer tools on an existing conversation, bind them to an
explicitly approved session and connection, and exercise renewal
and detachment while idle. Reading history does not grant that access.

## Replaying the live captures offline

Keep the three private recording directories for each adapter in the
order shown below. The sender and recipient come from opposite runs
of the pair. The test only reads the captured JSONL files. It checks
the two original input IDs against the receipts, then compares the
complete text of the live and cold messages, including whitespace.

```powershell
$env:GORYNYCH_RECORDED_CLAUDE_STEERING = @($claudeUser, $claudeSender, $claudeRecipient) -join [IO.Path]::PathSeparator
$env:GORYNYCH_RECORDED_CODEX_STEERING = @($codexUser, $codexSender, $codexRecipient) -join [IO.Path]::PathSeparator
dotnet test --project tests/Gorynych.Tests -c Release --filter 'FullyQualifiedName~NativeProcessRecordedSteeringOverTwoBridges'
```

Use absolute directory paths. Each profile replays the cold root
updates before the marker under three fresh addresses on a scripted
adapter. Two stdio bridges open those tabs in opposite orders. After
a service restart they must recover all three on the retained host.
The check compares each message and tool update in sequence on both
passes. The bridge consumes the second replay marker internally.
The projection omits cursors and removes a null `capabilities` field
from tool updates. A non-null value in this fixture fails the check.
No recorded tool is executed. The adapter log must contain one
initialization, two resumes per address and no new session, prompt,
Steer or cancel.

The Windows rerun at `b9f13db4` compared 11 Claude messages in 32 visible
updates and 12 Codex messages in 30 updates. Both sets included three
tool events. Managed Release, its copy without SQLite and Native AOT
produced the same sequences.

A separate load check gave six bridges the six possible opening orders
of these three addresses. All started together and reconnected across
four service restarts. On each build and adapter profile the upstream
log had one initialization and 15 resumes, one per address per pass.
The six clients together saw 90 complete histories. Each stand started
the service five times and left no open pipe. No tool ran and the
captured inputs stayed unchanged.
