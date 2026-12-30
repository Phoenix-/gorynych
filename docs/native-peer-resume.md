# Peer tools on existing pilot roots (#207)

This experiment runs on private pipes with temporary service data, one
selected ACP v2 adapter per service, no production peers and no journal.
The external coordinator owns the mailbox. The editor can view a root
before the coordinator has any authority to send on its behalf.

The [foreground pair coordinator](native-pilot-pair.md) uses the same
opening sequence for two operator-selected Codex sessions with independent
workspaces. Its command loop can keep both subscriptions open after
binding without any scripted input.

## Opening steps

1. The test supervisor chooses the exact existing writer IDs. It generates
   one random token and server name per opening, and starts the isolated
   service with a separate `--native-test-peer-pin` for each one. The pin
   is the SHA-256 digest of the adapter, root, name, private pipe and token
   serialized as a JSON array. Only direct test launches with explicit
   `--native-test-write-root` entries accept pins. Remembered settings
   and bridge startup omit them.
2. Open the root with an ordinary reader. Wait for a complete history,
   idle foreground, no background work and a live, writable route. A
   name in the catalog or a historical message cannot establish this.
   For a tool change both the current reader and the new opening must
   have an explicit empty background on the latest root idle. Missing
   or null means unreported, even after an earlier complete snapshot.
3. On a dedicated direct connection, request
   [ACP v2 session/resume](https://agentclientprotocol.com/protocol/v2/session-setup)
   with `replayFrom.type` set to `start` and a single
   [MCP stdio server](https://modelcontextprotocol.io/specification/2026-07-28/basic/transports/stdio).
   The only supported command is this test service executable in
   `peers` mode with the approved pipe and token, an empty environment
   list and no extra arguments. The service rebuilds the declaration.
   A normal multi-tab RPC cannot be repurposed for this step.
4. Force a fresh adapter resume even when a short local replay is available.
   The host checks that this opening still covers the same idle position
   immediately before the write. A child update, a gap or a disconnected
   owner blocks it. An unrelated root can advance independently.
5. The supervisor waits for both dedicated connections to succeed before
   authorizing the exact letter and the linked reply. A tool call, an
   accepted envelope and a native insertion are different observations.
   The coordinator checks the message ID, target root and exact input.
   Session creation and history access alone grant no mailbox rights.

## Lifetime

A published ordinary reader anchors the opening. If the editor has seen
the response but the service is still publishing the subscription, the
supervisor waits for that exact reader or a disconnect. The final check
runs at the adapter writer. Activity ahead of that write belongs to the
live stream and invalidates the sampled idle position.

A new reader can share a short replay. When another native resume is
necessary, ACP replaces the active MCP declarations. Claude ACP
`276c49c` calls `setMcpServers`. Codex ACP `8128d32` can refuse a refresh
during an active turn, a child operation or another pending opening.
The pilot forwards the same approved descriptor only while its dedicated
owner is still attached and the root is idle.

Codex can emit `unknown`, then `idle` without a background list, then
`idle` with `background: []` while it replaces the tools. The host marks
that first transition only on the active root, after dispatch and outside
historical replay. Both readers see the status changes. During the reset,
input, close and a new shared snapshot are blocked. A matching explicit
idle must arrive before the adapter replies. A late idle cannot repair a
missed boundary. The intermediate mark is private to the host link.

The service consumes a pin before attempting the upstream refresh.
A failed resume may already have changed the upstream tools. Closing the
dedicated connection invalidates the coordinator's permission. On the
next idle opening a refresh with an empty list removes the old declaration.
This does not promise immediate termination of an MCP subprocess in the
harness. A replacement coordinator needs a fresh grant. A normal service
restart has no saved grant. The test supervisor is responsible for issuing
new tokens when starting a new service.

Both a disconnect and an explicit `session/close` on the dedicated
connection detach that reader without cancelling work started in an
editor. A negative answer or a read-only result cannot publish an owner.

## Checks

The scripted suite covers both adapter profiles, a shared host with two
roots and separate services. `NativeProcessPilotPeersSteerAfterResume`
first opens each existing root through a normal editor bridge. The
coordinator then opens the two dedicated connections, steers the active
recipient and delivers the linked reply to the idle sender. On release
each root must reopen without tools. Two readers check the cold history
against the original input and both new addressed messages.

`NativeProcessPilotPeersResumeLive` is separate and opt-in. It creates
temporary native test conversations without peer tools, records the
first user IDs and stops their hosts before opening the pilot. The test
accepts no existing session IDs from its environment. With
`GORYNYCH_LIVE=1`, set `GORYNYCH_LIVE_RESUMED_PAIR` to `codex-acp` or
`claude-acp` to select the sender in a mixed pair. Set it to `codex-pair`
for two roots on one Codex host. Set the corresponding adapter entries
as in the [live Steer tests](native-steering.md#live-control-on-windows).
The first two directories printed by the seeding steps hold the original
turns. The pair line identifies the evidence directories of the pilot.
For one shared host omit the last argument below.

```powershell
python -B research/probes/windows/native_resumed_peers.py --check-guards $seedA $seedB $sender $recipient
```

The offline check compares both original inputs and answers with each
reader's history at the adapter. It checks the MCP server names, the
two tool receipts and their reply link, exact user and assistant messages,
the opening without tools on release and the fresh host after shutdown.
The observer records the process, root and update count for each adapter
reply. For each of the four openings the checker also requires explicit
idle with no background at the reply boundary. The cold process starts
its count at the original user message. Seventeen corrupted copies of each
successful trace must fail, including a missing receipt and an early
reply. No token, server arguments or session catalog is needed for the
comparison.

## Closing one peer

`NativeProcessPilotPeersRequireFreshGrantsAfterClose` keeps a second
writer on the same host. The first peer disconnects, then the last
ordinary reader closes its root. The remaining peer sends one input.
Reopening the closed root requires an ordinary resume without servers
before a new grant works. The old grant stays spent. The two writers
receive distinct answers even when the adapter assigns the same message
ID to both inputs.

The optional timer exercises the same sequence after a disconnect
without an explicit close. It uses both scripted profiles, a real
ten-minute deadline and no live agent.

```powershell
$env:GORYNYCH_TEST_NATIVE_IDLE = '1'
dotnet test --project tests/Gorynych.Tests -c Release --filter 'FullyQualifiedName~NativeProcessPilotPeersAfterIdleUnload'
```

## Replaying the four openings

`NativeProcessRecordedPeerOpenings` reads only saved updates, the
receipt positions and the recipient ID for sorting the shared capture.
It creates two new local addresses per test. A scripted adapter emits
the original rows from the first user header up to each adapter reply.
It skips the live exchange and late notifications between openings.
The two histories after the exchange come from the saved source. The
fixture sends no prompts, reuses no credentials and never calls tools.
It compares IDs and full messages, tool patches, markers and the two
clients on the replacement host.

Use the capture directories from the three live pairs. Give the
single-host directory to `GORYNYCH_RECORDED_PEER_PAIR`. For each adapter
supply its two mixed-pair directories in sender then recipient order.

```powershell
$env:GORYNYCH_RECORDED_PEER_PAIR = $codexPair
$env:GORYNYCH_RECORDED_PEER_CODEX = @($codexSender, $codexRecipient) -join [IO.Path]::PathSeparator
$env:GORYNYCH_RECORDED_PEER_CLAUDE = @($claudeSender, $claudeRecipient) -join [IO.Path]::PathSeparator
dotnet test --project tests/Gorynych.Tests -c Release --filter 'FullyQualifiedName~NativeProcessRecordedPeerOpenings'
```

## Observing two roots on one connection

The Windows runner below opens both roots from the catalog on one
additional stdio connection. Its only outbound requests are initialize,
list and resume. The test pauses before the exchange until this observer
has received both previous turns, both replay boundaries and explicit
idle states. Only the two dedicated connections can run the scripted
exchange. The observer must see one completed turn at the recipient
and two at the sender. The runner compares all message IDs and texts
to the independent adapter trace and checks the reply link.

```powershell
python -B research/probes/windows/native_pilot_editor.py
python -B research/probes/windows/native_pilot_editor.py --check $observation --check-guards
```

The default run uses the scripted adapter and no GUI. Its observer reads
the full [ACP v2 catalog](https://agentclientprotocol.com/protocol/v2/session-list)
before opening either thread. An empty page can have a successor. Only
an absent or null `nextCursor` ends the list. A failed page, repeated
cursor, missing root or wrong workspace prevents both opens. The
optional offline guard check splits discovery across three pages with
an empty cursor and an empty middle page. It also checks that nine
corrupted copies of the trace fail. The original files stay unchanged.

Pass `--open` to use an isolated Zed profile. Stay in Restricted Mode.
Open the first existing thread on **207 reopened pair**, then the
second. Leave both inputs empty and close only the test window after
checking both replies. The runner checks the order of the catalog pages
and the observer connection before releasing the exchange.
Failure or timeout withdraws the bridge. The observer never receives
either peer token.

The separate `--live` option requires `GORYNYCH_LIVE=1` and an explicit
`GORYNYCH_CODEX_DIALOGUE_ENTRY`. It incurs model calls on two new
test roots and accepts no session IDs. Omit it for scripted checks.

## Native runs on Windows

All three pairs passed with private native conversations. Codex used
`2.17.0-gorynych.1`. Claude used the local adapter build `276c49c`
and recorded `claude-haiku-5-5` in both transcripts. A new conversation
completed one tool-free turn before each test. The seed service then
shut down. No working conversation was enrolled.

| Sender | Active recipient | Adapter hosts during the exchange | Steer insertions | Linked replies |
| --- | --- | ---: | ---: | ---: |
| Codex | Codex | 1 | 1 | 1 |
| Codex | Claude | 2 | 1 | 1 |
| Claude | Codex | 2 | 1 | 1 |

Each pair had three ordinary calls to `session/prompt` after seeding.
Two started the exchange and the third delivered the reply to the idle
sender. The recipient got the letter through `_session/steering` during
its running turn. Neither the new host nor the editor bridge resent
anything. Across six roots the adapter saw 24 resumes and no cancels.
The first opening, the opening with tools, the release and the cold
opening each had one replay marker per root. The final direct reader
and the editor bridge both saw the earlier input and the addressed
messages with the expected IDs and texts.

## Two existing threads in Zed

On 30 December 2026 two new Codex test conversations each completed a
private turn before either was given peer tools. The seed processes
stopped. The pilot opened both existing roots on one new adapter host,
then the coordinator registered a separate server for each. The operator
chose Restricted Mode in a disposable profile of Zed Gorynych and opened
the two threads in sequence. Zed displayed one thread at a time and
kept both subscriptions on a single stdio connection.

Zed sent one `initialize`, 24 `session/list` requests and two
`session/resume` requests. Both roots appeared on the first page. All
23 later pages had different cursor positions and no selected roots.
Zed sent no prompts, corrections, cancellations or tool replies. The
observer forwarded 101 updates. Both histories arrived before the
coordinator started the exchange.

The sender displayed the accepted Steer, the linked return envelope
and the expected final code. The recipient displayed the injected letter,
the accepted `reply_message` result and the same final code. The recipient
completed one turn and the sender completed two. The adapter records
on a new host matched both editor histories, including the inserted
message IDs, full text and tool results. The external mailbox recorded
one addressed correction and one linked queued reply.

This run used the managed service build. It did not install a coordinator,
enroll working conversations or authorize future requests. The separate
[manual Steer check](native-steering.md#manual-run-on-windows) used
a scripted adapter and a user correction in Zed.
