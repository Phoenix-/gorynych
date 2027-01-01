# Streaming native history through the pilot (#207)

The [isolated pilot](native-pilot.md) uses the harness as the source for
each full replay. The connecting editor owns the view. Gorynych forwards
the stream and keeps the routing and lifecycle state needed to continue
the dialog. It has no cumulative byte or row allowance for a fresh replay
or for delivered live messages. It creates no history file.

## What crosses the wire

The editor and adapter use [ACP v2 session setup](https://agentclientprotocol.com/protocol/v2/session-setup)
with `session/resume` from `start`. The [subagent rules](https://agentclientprotocol.com/protocol/v2/subagents)
apply to native subagents. Each announced address needs its own
`replay_complete`. Independent interactive tabs have their own root IDs.

1. The conductor reserves a read on the current host connection and starts
   receiving pages while the adapter is still replaying. The existing
   private host control RPC carries a per-opening token, root and successive
   page numbers under `_meta`. Neither the agent nor the editor gets this
   control data. A different connection cannot advance or release the read.
2. [NativeIngress](../src/Gorynych.Service/NativeIngress.Relay.cs) can queue
   two pages per opening. The next page applies backpressure to the ordered
   adapter reader. A page closes at 256 updates or about 512 KiB. An ACP
   notification stays whole, so the final notification can exceed that target.
   While a pull is waiting, the host checks every 250 ms for an unfinished
   history page and forwards its available rows. A slow source can show
   progress without first producing 256 messages. Flushing part of a page
   does not renew the space available for a short shared replay.
   The reader, writer and JSON encoder also hold in-flight frames. The
   process working set also includes those copies and the runtime.
3. [The service](../src/Gorynych.Service/SessionFeed.NativeRelay.cs) checks
   each address and validates the opening as it goes. It sends full pages
   immediately. The host seals the last page at the adapter's reply.
   The service waits for the host's load response before it validates
   that page. This keeps an invalid tail from releasing the same root
   to a new open while the previous load still owns it. The response
   position must agree with the end of the stream. A live update after
   the response cannot complete a broken opening. When the source refuses
   the load, the private page reply indicates this with `loadFailed`.
   The client receives the error from the load RPC even if the page reply
   arrived first. A missing page during an unfinished load still aborts
   the transfer immediately.
   Historical tool content and terminal output go directly to the
   client without a second compatibility transcript or a permanent index
   of completed messages. The pilot forwards
   [ACP v2 content](https://agentclientprotocol.com/protocol/v2/content)
   including resource links, embedded resources and audio. It preserves
   opaque content blocks without opening a URI, executing data or deriving
   an address or a tool permission from the payload.
4. Only a successful downstream response activates a reader. A failed
   opening can expose a prefix. A marker confirms the replay of its own
   address. It grants no input rights. Missing child markers, unknown
   ownership, a changed route or a gap fail the opening. The client can
   retry from the beginning. A disconnect releases blocked page writers.
5. The deadline for a downstream write applies per notification.
   During automatic reattachment the pilot bridge measures 60 seconds
   of inactivity across the tabs recovering on one ordered connection.
   The adapter can serve several resumes one at a time. Progress on the
   first history or an unfinished child keeps a queued tab alive. Traffic
   on unrelated sessions and updates after an address's replay marker
   cannot mask a stall. There is no total deadline for a progressing replay.

## Joining and reconnecting

A short opening can be shared. The live feed retains up to one page of
delivered content to serve a quick join. After that window moves, a late
reader of an idle root gets another full adapter resume. Readers already
on that root see only live changes. The service joins the new reader at
the exact host position of the reply and appends any later updates once.
Opens of the same root serialize. Different roots can replay concurrently.
A slow reader can apply backpressure to other traffic sharing the same
ordered adapter connection.

A Codex session can have pending questions after its turn has finished.
In the full catalog, a fresh replay can coexist with session-scoped
`elicitation/create` forms marked `_meta.codex.delivery = "async"` on
the exact RPC that owns that root. Every outstanding request must qualify.
A permission, an unmarked form, a tool or request scope, an active turn
or unconfirmed background work still blocks this path. The original form
pins the host across editor disconnects and service updates. Only attached
clients supporting forms receive it. A reader without form support cannot
decline it on the user's behalf. An idle stream with a previously published
automatic peer server can reuse that same declaration after its last
editor leaves. This does not authorize a new peer owner.

If a second client cancels partway through a new replay, the host keeps
that replay out of the first client's live stream through the adapter's
reply. The same opening rejects new input and idle close at the adapter
writer until that reply arrives. The adapter can return a read-only
restriction even after the second client has left. The host relays just
that restriction as a current `session_info_update` to existing readers.
A subsequent explicit `full` update allows input again for an otherwise
authorized reader. Another root and a replacement opening are independent.

A pilot service can ask the host to pace new live updates. Both sides
must opt in with `paceLive` on their [private metadata](https://agentclientprotocol.com/protocol/v2/extensibility)
for the current follow request and response. Once a page of new updates
is outstanding, the host waits for a pull that frees space on that root.
A repeated read of an old page cannot free the same space twice. Losing
the service link, ending the opening or missing a pull for 750 ms releases
the producer. The next negotiated pull can enable pacing again.

At two outstanding pages the background pump gives the active reader
furthest behind up to 250 ms to catch up. A reader that made no progress
gets no further pauses at that position. Input and close can still refresh
the current state. The pump does not deliberately pause for older hosts.

The host retains the live ring as UTF-8 JSON. Its byte budget counts the
encoded update and the UTF-8 lengths of both session addresses. Every read
decodes a new copy, including explicit nulls in partial updates. The
budget excludes runtime object overhead and data in transit.

The service discards delivered rows as readers advance. A lagging reader
can lose its subscription at 65,536 outstanding rows or 64 MiB of
outstanding payload. A gap requires an explicit new opening. The pilot
also keeps current ownership, subagent addresses and unfinished work for
routing and lifecycle decisions.

The pilot releases terminal and tool IDs on their final updates. Some
abandoned work never gets a final update. Under the
[ACP v2 background rules](https://agentclientprotocol.com/protocol/v2/prompt-lifecycle)
an explicit `idle` with `background: []` from the owner also clears
its remaining declarations, provided a child mirror is not still listing
work. A missing list, an empty list during a foreground wait or another
address becoming idle cannot clear them. The next list needs current
evidence for each terminal and tool. An address or a tool ID alone
cannot restart work.

A busy adapter can be waiting for approval or running a foreground or
background task. Opening another reader in that state requires a complete
retained opening. If the prefix has left the buffer, the service refuses
that join until a new full resume is safe. The same constraint applies to
taking over a busy tab after a service restart. A fresh idle resume works
independently of the previous history length. An old cursor or a successful
replay never authorizes resending a prompt.

## Verification

Run the following in a test checkout with .NET 10. The scripted source and
the checker generate and consume one message at a time. The large run
sends 70,000 history messages per read, followed by 70,000 live messages
with two readers. Each message contains 1,792 ASCII text bytes. The two
profiles switch the order of the direct reader and the stdio bridge.

```powershell
$env:GORYNYCH_TEST_STREAM_ROWS = '70000'
dotnet test --project tests/Gorynych.Tests -c Release --filter 'FullyQualifiedName~NativeProcessStreamsFromStartThenContinues'
$env:GORYNYCH_TEST_STREAM_ROWS = $null
```

Set `GORYNYCH_TEST_STREAM_SLOW=1` for the default-size run to delay the
first reader by 150 ms for each of the first 768 messages. The test
records first-message and total times and peak working sets. The default
run also exercises the join and the next input. The separate
`NativeProcessStreamsTwoCommandHistoriesIndependently` check interleaves
two command histories on one host. It checks address, order, tool content,
terminal output and both live continuations. It accepts a test fixture
directory via `GORYNYCH_TEST_STREAM_PAIR` with `left.jsonl` and `right.jsonl`
in the format generated by the test. Keep user data out of fixtures.

With no directory specified, `GORYNYCH_TEST_STREAM_COMMANDS` selects the
command count per tab (default 300). The generated histories use identical
tool and terminal IDs across tabs with different terminal output. Set it
to `24000` to send 72,002 updates per tab with 93.75 MiB of terminal output
each, plus tool and terminal fields. Both opens share one client connection.
The first pair interleaves one update at a time. A second client reads both
histories again, then each client submits one input on a different tab.

Set `GORYNYCH_TEST_STREAM_PAUSE=1` with at least 8,192 messages to
pause the client after the first row. The scripted adapter records one
byte in a test counter for each 128 complete writes to stdout. The test
waits until the counter is stable for a second, checks that the source
has more rows to send, then resumes reading. It checks every message,
the marker, the second open and the subsequent live turn.

The `NativeProcessStreamsPastAPausedLiveReader` check pauses the direct
reader after the first live message. Its default 512 messages fit in
the live buffer. Set `GORYNYCH_TEST_STREAM_LIVE_LAG=1` to hold that
reader through 40,960 messages (70 MiB of text). The editor on the
stdio bridge must receive every message, the accepted input ID and
its reply. The paused reader must either catch up in the short case
or lose the connection in the overflow case. The test checks for
one upstream prompt and no cancel.

`NativeProcessStreamsAtDifferentReaderSpeeds` puts the slower reader
on the stdio bridge and pauses it for 35 ms after each 64 messages.
Set `GORYNYCH_TEST_STREAM_LIVE_LAG=1` for 65,536 messages instead of
the default 2,048. Both the bridge and direct client must get all live
messages, the submitted ID and the final reply on their original opening.

Set `GORYNYCH_TEST_STREAM_RECONNECT_SLOW=1` for
`NativeProcessStreamsBothTabsAcrossOneBridgeRestart` to hold each of the
first 600 messages on the returning bridge for 120 ms. The two tabs share
one host. Their histories have matching message IDs and different text.
The second tab must wait more than a minute and then finish on the same
connection. The test checks both sequences, one visible marker per tab
and zero input or cancel requests.

## Measurements on Windows

On both managed and Native AOT builds, with two logical processors, the
writer stopped in the same range of **1,024 to 1,151** completed rows
with 8,192 and 81,920 messages (14 and 140 MiB of text). All eight runs
completed in order after the pause. The range includes buffering by the
OS, bridge and RPC layers. It describes these frame sizes and pipe settings
only. The managed measurements below used separate runs without the pause.

A Release run with the scripted adapter used the same four logical
processors for both message counts. The first client used the stdio bridge
on the Codex profile and the direct pipe on the Claude profile. Each
dialog then opened on the other transport. Both readers also checked the
same number of new live messages after one explicit input.

| Profile | Messages per replay | Text MiB | First row ms | First replay s | Service peak MiB | Host peak MiB | Bridge peak MiB |
| --- | ---: | ---: | ---: | ---: | ---: | ---: | ---: |
| Codex | 70,000 | 119.6 | 733 | 7.90 | 113.9 | 100.8 | 63.9 |
| Codex | 140,000 | 239.3 | 631 | 13.29 | 104.8 | 100.1 | 64.4 |
| Claude | 70,000 | 119.6 | 668 | 6.52 | 106.6 | 96.8 | 64.2 |
| Claude | 140,000 | 239.3 | 640 | 12.76 | 109.5 | 99.4 | 64.1 |

Those are each process's peak working set sampled after replay, including
startup, serialization and runtime memory. The editor and harness are
outside these numbers. The 1,536-message slow-reader control took 120.8
and 120.1 seconds to finish its first replay. The first message reached
each reader within 0.7 seconds. A separate interleaving test used command
fixtures with generated values matching the update types and sizes of two
real command histories. It delivered 33,260 and 46,528 updates including
the scripted marker and current state for each root, through both readers.

In a separate two-processor run with 24,000 generated commands per tab,
the bridge received both first updates within 1.86 seconds and both
72,002-update histories in 14.65 seconds. The direct reader's pair took
13.81 seconds. The service peaked at 128.8 MiB. Both readers matched the
ordered commands on both tabs and saw both live replies once.

The Windows Native AOT pilot at `da955c25` streamed the same inputs and a
larger 1,120 MiB history. To repeat the large run, set
`GORYNYCH_TEST_STREAM_ROWS=655360` and `GORYNYCH_TEST_STREAM_PAUSE=1`.
The two scripted adapters each stopped producing at 1,024 to 1,151 rows
when the first reader paused. Both clients on each profile received the
whole history in order, followed by 655,360 new messages after one input.

The times cover the first replay. The working set columns show peaks in
MiB over both opens, then over the entire run including live delivery.
The bridge opened first on Codex and second on Claude.

| Profile | Messages per replay | Text MiB | First row ms | Replay s | Replay service | Replay host | After live service | After live host |
| --- | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: |
| Codex | 70,000 | 119.6 | 263 | 6.25 | 72.9 | 64.5 | 81.3 | 399.6 |
| Claude | 70,000 | 119.6 | 252 | 4.75 | 76.2 | 86.1 | 89.2 | 395.3 |
| Codex | 140,000 | 239.3 | 269 | 12.28 | 73.8 | 67.5 | 94.8 | 394.2 |
| Claude | 140,000 | 239.3 | 251 | 9.27 | 73.8 | 68.0 | 91.4 | 400.8 |
| Codex | 655,360 | 1,120.0 | 256 | 54.87 | 76.8 | 81.9 | 88.6 | 413.8 |
| Claude | 655,360 | 1,120.0 | 288 | 53.96 | 74.1 | 72.9 | 91.5 | 422.1 |

Increasing the history more than ninefold kept the replay service peak
below 77 MiB on these runs. The high host peak during live input remains
a cost to watch. The host then keeps both a native window and a separate
reconnect buffer for the conductor. Process peaks include the runtime,
serialization and temporary copies. Larger frames, more concurrent tabs
and a growing live backlog can increase memory use.

On an earlier build both 1,120 MiB replays passed but the slower reader
lost its subscription during the live burst. A 65,536-message test with
a deliberately slower bridge reproduced the loss on managed and AOT.
After pacing, both clients received the entire burst. On AOT the slower
reader finished the 65,536-message case in under 48 seconds per profile.
Both readers finished the 655,360-message live phase in under 56 seconds.

In the live pause check both the editor and the paused reader got all
512 messages after the reader resumed. With the observer held through
40,960 messages, the editor got all 70 MiB and the reply in 4.01 seconds
on Codex and 3.85 seconds on Claude. Only the lagging connection closed.
Each run used one upstream prompt and no cancel.

`NativeProcessStreamsCreatedTabAfterByteEviction` opens two new tabs.
The first gets six inputs of about 96 KiB each and the second gets one
of the same inputs. A second reader reuses the short history and triggers
exactly one adapter resume on the larger tab. Both readers then see one
more explicit prompt and its reply on that tab. The two profiles passed
with overlapping message IDs, no cancellations and no stored transcript.

All sixteen `NativeProcessStreams` cases also ran against a managed test
copy without `e_sqlite3.dll`. The control copy passed the SQLite WAL
check before the isolated run.

`NativeProcessStreamsToReturningReaderAfterTheBusyTurn` drops a second
reader after both clients receive 640 scripted messages. While the writer
is busy the returning reader gets a refusal before any replay or input
reaches the adapter. When the writer finishes, a new open on the same RPC
returns all 642 messages and accepts another explicit prompt. Both readers
then have exactly 644 messages. On both profiles, under managed and Native AOT,
there were three adapter resumes, two prompts and no cancellations.

`NativeProcessStreamsAfterFinishingAnUnretainedTurn` restarts or abruptly
stops the isolated service during that turn while the host stays alive.
The bridge reconnects without a usable opening. The host finishes the
turn once. After idle, the old bridge still cannot send until a successful
explicit open. That open, on the same bridge after restart or a direct
client after a crash, includes the accepted ID and the final reply.
A second explicit prompt succeeds. Each of the four cases passed on
both builds with exactly two resumes, two inputs and no cancellations.

### Losing a long busy tab in Zed

A service restart can leave the editor's stdio connection alive while
a single `session/resume` inside the bridge fails. The native bridge
retries an internal resume after 250, 500 and 1,000 ms when the service
reports unavailable replay or an incomplete stream before sending any
session updates or questions for that root. This covers a short gap
between pipe availability and host inventory. An explicit editor request,
other errors and partial replays never enter this retry loop. The other
tabs resume concurrently, but queued editor commands wait for the handshake.

If the refusal persists, the bridge marks that tab read-only using the existing
[`session_info_update` metadata](https://agentclientprotocol.com/protocol/v2/extensibility).
It reports [unknown activity](https://agentclientprotocol.com/protocol/v2/prompt-lifecycle)
without a stop reason or a background list. Other tabs can finish
reattaching. A refusal of an explicit open goes to its caller as usual.
Both the isolated pilot and the native catalog enable these notifications.

In the native catalog, a fresh full opening can move an idle session off
a stale host before the periodic sweep. The previous reader must have
detached after a successful opening with a complete root user message
from adapter history. Only one bit of evidence is kept alongside the
unattended cursor. The old host still checks the cursor at close. An
attached reader, pending question, busy root or missing proof prevents
this early move. After a service restart the first opening may therefore
still use the previous host. A later reload can move it once the last
reader disconnects. No reader is forcibly detached.

The host can still be finishing the accepted turn. Wait for it to finish,
then choose **… → Reload Agent** in the affected Zed thread. If the
adapter is still busy the fresh opening can also fail. Retry the opening
later. Do not send the correction again. Switching tabs can reuse the
same stale view. A successful new opening restores the history from the
adapter and checks input rights again.

#### Reproduce the scripted case

In a Windows Release checkout with the service and test adapter built,
run the [manual probe](../research/probes/windows/native_busy.py).
It uses a fresh Zed Gorynych profile, a private pipe, a scripted
`claude-acp` adapter and a test workspace. Use only the sample inputs.
The fixture saves the scripted messages and the editor's ACP trace in
its printed temporary directory.

```powershell
python -B research/probes/windows/native_busy.py --open
```

1. Stay in Restricted Mode. Open Amber under Gorynych Test 207.
   Check the last line of the initial replay, `Amber history 640 of 640`.
2. Send `start 207`. Queue `update 207` during that turn and select
   **Steer** once. The probe waits for the correction and its receipt,
   holds the turn open and restarts only the test service.
3. Once Amber is read-only, the probe releases the adapter. Choose
   **… → Reload Agent**. Look for each input once and a reply containing
   `received` and the correction ID.
4. Send `back 207`. Check for `Amber reply 4` and close the test window.
   The probe waits for the bridges to leave before shutting down the
   test service. Repeat the [offline checks](../research/probes/windows/native_busy_check.py)
   with `native_busy.py --check <fixture-directory>`.

On 2026-12-30 a manual run in Zed Gorynych completed these steps. The
first open delivered 642 messages. The same adapter survived the service
restart. The original editor connection received the lock and `unknown`.
Visiting Locked and returning to Amber reused the view. Reload Agent
started a new connection and delivered 645 messages before the replay
marker, including the accepted correction with its original ID and the
reply. The next input and reply brought the count to 647. The adapter saw
two ordinary prompts, one Steer and zero cancellations. The hint initially
said to close and reopen the tab. It now names the menu action.

The [process test](../tests/Gorynych.Tests/ClientV2FaceTests.NativeProcessBusy.cs)
also covers an abrupt service exit and both scripted adapter profiles.
It closes the old bridge before the adapter may finish. An immediate
reload fails without exposing a partial transcript, submitting input
or cancelling the turn. A later reload after idle checks the replay
against the source and submits one explicit input.

#### Native writer recovery

The [opt-in process test](../tests/Gorynych.Tests/ClientV2FaceTests.NativeProcessBusyLive.cs)
starts each run with a new native dialogue outside Gorynych. The first
prompt includes a line of 92,160 plus signs. Each takes six bytes in the
current host JSON encoding. The test measures the actual encoded updates
before the first replay marker and requires more than 512 KiB. It never
edits the harness transcript, reshapes traffic or delays a terminal update.

The pilot opens just that root for writing through the editor's stdio
bridge. It waits for the resume reply and explicit idle with an empty
background list. On the next turn it sends one correction while running
and waits for both the injection receipt and the matching user echo.
It then restarts the isolated service. The test requires the same host
to report one active turn after the stale bridge receives read-only and
`unknown`. An early natural finish fails this timing check.

After the host finishes, a new bridge resumes from the start and sends
one follow-up. A third opening on a replacement host reads only. The
[offline check](../research/probes/windows/native_busy_live.py) compares
the adapter's live output with both replays and all bridge views, including
message roles, order, IDs, whitespace and the position of each replay
marker. It checks the service and host lifetimes independently in their
logs. `--check-guards` alters ten copies in memory, including a duplicate
Steer, a wrong receipt and false background information.

This test uses real model calls and leaves a new test dialogue in the
harness. Choose one adapter at a time. Use the
[Steer-capable builds](native-steering.md#live-control-on-windows) and set
its matching entry path, `GORYNYCH_CODEX_DIALOGUE_ENTRY` or
`GORYNYCH_CLAUDE_PROCESSING_ENTRY`. For Native AOT, set
`GORYNYCH_TEST_NATIVE_EXE` to the isolated service executable.
Use a separate test shell. Pass the evidence directory from that test's
TRX output to the offline check.

```powershell
$env:GORYNYCH_LIVE = '1'
$env:GORYNYCH_LIVE_BUSY_RECONNECT = 'codex-acp' # or claude-acp
dotnet test --project tests/Gorynych.Tests -c Release --filter 'FullyQualifiedName~NativeProcessPilotBusyReconnectLive' --report-trx
python -B research/probes/windows/native_busy_live.py $evidence --check-guards
```

On Windows on 2026-12-30 both writers passed on the Native AOT service
from `9e8effe7`. The client here was the editor bridge without a GUI.
Opening sizes count UTF-8 bytes of the encoded updates before the marker.
They exclude the address and RPC envelope. The Codex response followed
the correction. Claude also emitted a separate answer before the correction,
which appeared in both replays.

| Adapter | Opening bytes | Messages after reload | Messages after follow-up and cold open |
| --- | ---: | ---: | ---: |
| Codex ACP 2.17.0-gorynych.1 | 553,857 | 5 | 7 |
| Claude ACP `276c49c`, Haiku 5.5 | 553,753 | 6 | 8 |

Each adapter saw three resumes, two ordinary prompts, one Steer and zero
cancels after setup. Recovery sent no additional input. Both working
sessions and the installed service were outside the test.

### Reopening an unloaded tab

A Codex adapter can report the previous unload during the next
[`session/resume`](https://agentclientprotocol.com/protocol/v2/session-setup).
The history can be complete while the observer still lacks a current
[foreground snapshot](https://agentclientprotocol.com/protocol/v2/prompt-lifecycle).
After the root marker, the pilot can forward an initial `unknown` followed
by `idle` with `background: null`. Neither establishes a usable opening.
The same root must supply a known state with an explicit, valid background
list before the adapter answers. Listed work retains its hold.

A child's state, a title or a status in `_meta` cannot discharge that
requirement. Even a complete snapshot after the reply comes too late.
A [peer refresh](native-peer-resume.md) can have a similar sequence.
When the host marks that reset, the new reader must see explicit idle with
an empty list. A background hold lets an ordinary viewer resume but blocks
changes to the peer tools. Neither path retries the previous input.

An established reader, an existing foreground interval and a creation
are outside this exception. The client must still receive a successful
response before sending input. A viewer remains read-only.

The [scripted comparison](../tests/Gorynych.Tests/ClientV2FaceTests.NativeProcessReopen.cs)
moves only the final snapshot across the reply on the same connection.
A separate [read-only test](../tests/Gorynych.Tests/ClientV2FaceTests.NativeProcessBusyIdleLive.cs)
opens an existing **test fixture** twice on one real adapter. The fast
case sends an explicit `session/close` on an idle viewer. The second
disconnects the last reader and waits for the default ten-minute unload.
Neither test creates a session, sends a prompt, steers or cancels.

Use the same matching adapter entry and original evidence directory as
in [native writer recovery](#native-writer-recovery). Supply the test
directory's 32-digit hexadecimal name, distinct from the native session
ID. Set `$closed` and `$timed` to the corresponding new evidence directories
from the two test reports. The offline check compares the original
messages with the adapter and both client views. It counts only states
before each upstream response and measures the unload from the last
disconnect in the service log.

```powershell
$env:GORYNYCH_LIVE_BUSY_RECONNECT = $null
$env:GORYNYCH_LIVE = '1'
$env:GORYNYCH_BUSY_IDLE_FIXTURE = Split-Path -Leaf $evidence
dotnet test --project tests/Gorynych.Tests -c Release --filter 'FullyQualifiedName~NativeProcessPilotReopenAfterCloseLive' --report-trx
python -B research/probes/windows/native_busy_live.py $evidence --close $closed --check-guards
$env:GORYNYCH_TEST_NATIVE_IDLE = '1'
dotnet test --project tests/Gorynych.Tests -c Release --filter 'FullyQualifiedName~NativeProcessPilotIdleAfterBusyReconnectLive' --report-trx
python -B research/probes/windows/native_busy_live.py $evidence --idle $timed --check-guards
```

On Windows on 2026-12-30 the earlier Native AOT service (`9e8effe7`)
rejected Codex's second opening after both an explicit close and a
600.015-second idle unload. All seven messages were already present.
The explicit close capture shows the last complete state in update 51,
before the successful adapter reply. The service had already rejected
update 44 (`unknown`).

With the opening check in `2bdfd341`, explicit close passed on managed
and Native AOT. The default unload ran on Native AOT with the same test
sessions. Times are from the service log, starting at the last disconnect.

| Adapter | Idle until unload | Reopen time | Messages on both reads |
| --- | ---: | ---: | ---: |
| Codex ACP | 600.011 s | 0.120 s | 7 |
| Claude ACP | 600.013 s | 0.292 s | 8 |

Each run kept its adapter process, issued two resumes and one close,
and matched the original cold replay by ID, role, text and order. The
readers sent no new input. Each timing describes a single run of the
isolated service.

## Read-only comparison with Codex

The [optional comparison](../research/probes/windows/native_stream_check.js)
uses two temporary viewer aliases and two independent stdio clients.
Select an isolated service executable in `GORYNYCH_TEST_NATIVE_EXE`,
a Codex ACP v2 entry script in `GORYNYCH_CODEX_DIALOGUE_ENTRY`, its Codex CLI
in `GORYNYCH_TEST_STREAM_CLI` and two authorized test session IDs in
`GORYNYCH_TEST_STREAM_FIRST` and `GORYNYCH_TEST_STREAM_SECOND`.
Run `node research/probes/windows/native_stream_check.js` on Windows.

Run `node --test research/probes/windows/native_stream_check.test.js`
to check the fixture without a service, session IDs or agent installation.
Its scripted source accepts only initialization and reads from the two
expected IDs. The tests exercise rejected methods and aliases, a missing
child marker, refusal after partial output and the retry boundary.

The test adapter calls only `initialize` and `_session/read` on the actual
source. It supplies test titles and a scripted idle state after verifying
all replay markers. It checks the ordered stream in memory using a digest
of the addresses and public update bodies. This comparison omits session
info, cursors, usage, top-level metadata and controls removed by the
projection. The output contains aggregate counts and timings. This measures
transport of real history without taking a writer lock. It cannot establish
that the native session will accept a new prompt or reconnect during a turn.

With two actively changing Codex histories on Windows, the managed pilot
returned the following results on one service and one host. The fixture
kept the first client attached while opening both roots from the second
client. Bytes count native update bodies encoded as UTF-8. Times at the
client include source work. Each comparison uses its own source read.

| Reader | Root | Native updates | Native MiB | Compared updates | Markers | First update in seconds | Total seconds |
| --- | --- | ---: | ---: | ---: | ---: | ---: | ---: |
| 1 | A | 32,509 | 87.43 | 32,232 | 1 | 3.18 | 7.68 |
| 1 | B | 43,803 | 104.36 | 43,573 | 2 | 14.25 | 19.23 |
| 2 | A | 32,509 | 87.43 | 32,232 | 1 | 1.28 | 5.83 |
| 2 | B | 43,812 | 104.37 | 43,582 | 2 | 4.60 | 9.32 |

All four comparisons matched. B included a native subagent. Its first read
included two explicit snapshot-change refusals from Codex before it returned
any updates. The fixture allows up to three further read attempts on that
specific error before output starts. The pilot does no such retry. Real
data also exposed a rejected `resource_link` nested in tool content at
update 30,045. Both scripted profiles reproduce that failure on the
earlier build and verify that the addressed payload now reaches the client.

On the same Native AOT build as the 1,120 MiB test, all four comparisons
matched. A had 35,512 native updates (93.99 MiB). B had 46,174 and
46,177 updates (109.52 MiB each). The two clients matched 35,235 public
updates each on A and 45,944 and 45,947 updates on B. The last read of B
needed one retry by the fixture before output began. The first update
arrived in 1.31–9.64 seconds and the full streams took 5.18–14.58 seconds.
