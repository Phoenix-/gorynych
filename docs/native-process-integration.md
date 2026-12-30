# Native sessions across processes (#207)

[Native session integration](native-session-integration.md) now has an isolated
executable test. A plain [ACP v2 client](https://agentclientprotocol.com/protocol/v2/session-setup)
starts the stdio bridge. A second client connects directly to the service pipe.
Both use `session/resume` with `replayFrom: { "type": "start" }`. The service,
adapter host and upstream adapter run as separate processes. The tests never
start or stop the installed service. The [Zed checks](native-gui-integration.md)
also use the stdio bridge, including real reader windows and a scripted
permission request.

## Activation and ownership

The [test selector](../src/Gorynych.Service/NativeProcessExperiment.cs) needs
an explicit non-default pipe, a separate non-default data directory, one
offered upstream v2 adapter (`claude-acp` or `codex-acp`), adapter hosts,
`--no-peers` and AHP off. The selector is private to the test command line.
It is absent from settings, default launches and remembered arguments.
A test bridge carries its selection when it has to restart its service.
In `pilot`, [two bridges share a single launch](native-steering.md#two-bridges-on-one-service)
both at startup and when recovering their tabs.
Each test uses a new random pipe and creates its own data directory. The
mode belongs to the service on that pipe. Arguments passed to a bridge
select how it starts a missing service. They cannot change the permissions
of an already running service. Keep the pipe and directory exclusive to
the experiment and pass the same selection to all launchers. A rejected
mode or root selection reports the error on stderr and leaves a new
directory empty so a corrected launch can use it.

| Selector | Read | Input |
| --- | --- | --- |
| `--native-test-mode read --native-test-root ID` | One explicit root | None |
| `--native-test-mode read-many` with repeated `--native-test-root ID` | [Two to eight selected roots](native-multi-session.md) | None |
| `--native-test-mode pilot` | [Selected tabs and new dialogs](native-pilot.md) | Unkeyed text and [Steer](native-steering.md) on explicit writers and successfully created tabs |
| `--native-test-mode continue --native-test-root ID` | Same as read | One plain text block per unkeyed prompt on an active v2 subscription |
| `--native-test-mode new` | One direct v2 creation and its readers | Unkeyed text on the created opening. A direct client can opt in to [Steer](native-steering.md#steered-mail) there |
| `--native-test-mode new-keys` | Same creation boundary | Also allow [adapter-owned keys](native-session-keys.md) over direct v2 on this opening |

The test profile refuses other roots, v1 session calls, configuration
changes and deletion. Only `pilot` and direct unkeyed `new` can accept
`_session/steering`. Both require negotiated IDs from the adapter,
the current writable subscription and a running foreground turn. In
`new`, the direct caller must also negotiate IDs. Neither a bridge
joining `new` nor a client in `new-keys` can steer.
The bridge never advertises service receipt recovery
on this route. A request carrying a key cannot fall through to a service
reservation. The ordinary service outside this profile keeps its own rules.
The profile omits the archive capability. A viewer gets a read-only reason
in the session list and on open. An upstream interactivity update cannot
turn that reader into a sender. A [viewer](native-gui-integration.md#closing-a-viewer)
cannot cancel someone else's work. An idle close checks that the host
still has the same position for the session. The native stream owns foreground and
background state. The profile suppresses the parallel compatibility
activity snapshot and its change notifications.

The selected host generation includes `--native-test-ingress`. Only its
adapter host allocates a bounded `NativeIngress` shared with the upstream
connection before projection. The original follow profiles keep their
65,536-row and 64 MiB snapshot limits. The [pilot](native-streaming.md)
uses private host pages during replay and releases delivered content.
Its full replay can exceed both limits. An idle session normally gets
a new adapter replay after a restart. When a busy neighbor blocks that request,
the [pilot](native-pilot.md#reconnecting-during-an-approval) checks both
original openings on the same host. For a pending turn or active background
job, the surviving host can return the [original opening and its live updates](native-gui-integration.md#what-survives-a-restart)
if every row and the accepted reply boundary are still available. A late
pilot reader can need a new full replay. A successful response to an unkeyed prompt carries
the ID returned by the adapter. The bridge never resends an ambiguous unkeyed
call.

## Disconnect and idle unload

A reader disconnect does not cancel the user's work. An unkeyed prompt
can return its ID before the first `running` update. When the last client
leaves in this interval, the runtime continues following the dispatched
turn. Once the host reports its end, the service reads through that
boundary and releases the stream if no work remains.

For an unattended, verified idle session the service keeps the host link,
route epoch and last read position. The idle timer and generation sweep
can use that position once. The existing conditional close checks it
under the adapter writer. An intervening row for this root or one of its
children, a gap, a replaced opening or a host without the guard prevents
automatic close. An unrelated root can advance without blocking it as
long as the sampled position is still covered by the ring. After eviction,
a live follow can [refresh across unrelated rows](native-multi-session.md#concurrent-reads-and-reconnection).
An unattended session cannot refresh its own idle proof.
A generation change cannot evict an active reader or stop a shared host.

A dispatched input with an uncertain outcome leaves no automatic close
permission on that opening. A key response alone also cannot prove that
the turn ended. If the last reader leaves before a keyed input and its
terminal are visible, the host may remain loaded. An ID is never inferred
from text. An explicit close keeps the [client rules](native-gui-integration.md#closing-a-viewer).

The [timer tests](../tests/Gorynych.Tests/ClientV2FaceTests.NativeIdle.cs)
use a manual clock and change the stream between the service decision and
the host write. `NativeIdleUnloadRearmsOnRepeatedReturnsAcrossTheDeadline`
also drives 16 cycles on one scripted host for each adapter. A second reader
stays for one interval. Both disconnect, then a reader returns one second
before the old deadline. Only a full idle interval after that reader leaves
can unload the session. The test checks the growing history, insertion IDs,
explicit sends and upstream closes over eight hours of simulated time.

Set `GORYNYCH_TEST_NATIVE_IDLE=1` and filter on
[`NativeProcessIdleUnloadAt`](../tests/Gorynych.Tests/ClientV2FaceTests.NativeProcessIdle.cs)
to exercise the default ten-minute delay in isolated scripted processes.
One test disconnects two readers of the same session and reopens it after
unload. A second test disconnects one of two tabs on a shared host and
finishes a terminal in the remaining tab. Only the unattended tab should
close. Rejoining both must resume just that tab and preserve each dialog's
IDs, text and address.

The [pilot](native-pilot.md) test creates a second tab while the first
stays open on a bridge. The creator leaves after a completed turn. The
first tab receives another prompt while the timer runs. After the new
tab unloads, the test restarts the service with the original host. The
bridge resumes the first tab automatically. The new tab remains listed
and silent until explicitly reopened. Each tab gets its own `input-2`
for the same text. The adapter sees three prompts, three
resumes, one creation, one close and no cancellations in each profile.
All three tests check the service directory after shutdown and can run
on a managed test copy without the native SQLite library. The test clock
starts just before the last reader disconnects. The service can see the
pipe close while the client is still cleaning up. The test reports that
cleanup time separately and checks that no close has arrived five seconds
before the deadline.

## Storage and reconnection

In this profile the service and adapter host can start with no SQLite
database. The service builds a volatile session catalog and does not create
a journal or UI overlay. It skips draft recovery, peer configuration,
machine connections, mailboxes, spawn assignments, report producers and
delivery recovery. The host supplies no report callbacks. Access to a
missing store or an attempted durable catalog update fails immediately.
A normal launch with just `--no-peers` still checks its service storage.

The data directory still holds process identity, the host token, locks and
service logs. The test selector leaves remembered service arguments and
the clean shutdown marker alone. The operator must still reserve a separate
directory and pipe for the experiment. No transcript or key is migrated.
A pre-existing service catalog, even an orphaned SQLite sidecar, vetoes
`new-keys` before creation. For a returned ID the service also checks for
a legacy journal, trim marker or prompt receipt by name. Absence of these
files cannot authorize a retry. The exact creation and active reader on
the same link are still required.

In either creation profile discovery stays empty until the creator's
response is written and its reader activates. A list before that point
does not call the adapter. The service withholds the list notification
and omits the root from status, including a surviving host's session list.
An upstream creation rejected by the local legacy checks or an aborted
response leaves no conversation available for discovery. Tests hold the reply both
before and during the write and verify that the second client only joins
after successful activation. The creator can still send immediately
after the response delimiter under the existing RPC ordering check.

For idle sessions, discovery uses `session/list` scoped to the requested
workspace. The service stops paging on the selected root, discards other
records and keeps the root's location in memory. Concurrent readers with
no catalog entry share the first successful lookup. A failed search can
be attempted again. Native titles stay on the response page. In Claude a
title can contain the entire first prompt.

An adapter waiting for the user's permission or running a background job
may be unable to answer another `session/list`. On this route the single-root
profile can list the known workspace without calling the busy adapter. A
surviving host remembers the absolute `cwd` from the last successful follow
request until close. It includes these paths in the private host report's
[`_meta` extension](https://agentclientprotocol.com/protocol/v2/extensibility)
in the `nativeWorkspaces` field of `gorynych/host`. Only a selected root with work on
that exact live connection may use the returned location. It conveys no
title, transcript, permission decision or right to send. The service must
still retake the original opening. Missing rows or missing opening evidence
refuse the resume without starting a competing load.

[Process tests](../tests/Gorynych.Tests/ClientV2FaceTests.NativeRuntime.cs)
leave deliberately unusable service stores in the isolated directory. Both
clients recover the same IDs after a service restart and a fresh host.
The tests count actual adapter calls and check the old files byte for byte.
On Windows a separate managed copy without `e_sqlite3.dll` also passed
18 process cases covering creation, continuation, permissions and
background work. The SQLite smoke control on that copy failed to load
the missing library. The normal win-x64 Native AOT build keeps its
statically linked SQLite for ordinary service use.
The [offline two-phase check](native-mailbox-client.md#reproduction)
repeats the library control, discovery, [pilot](native-pilot.md) and
separate mailbox scenarios using one isolated service build.
[Active restart tests](../tests/Gorynych.Tests/ClientV2FaceTests.NativeProcessRetake.cs)
also list while a question or job is outstanding and count exactly one
initial upstream list and resume across the restarts.

## Evidence

[Process tests](../tests/Gorynych.Tests/ClientV2FaceTests.NativeProcess.cs)
and [guard tests](../tests/Gorynych.Tests/ClientV2FaceTests.NativeProcessGuards.cs)
use a separate [ACP process](../tests/Gorynych.FakeClaude/NativeProcessAgent.cs)
that counts calls. Two equal inputs have different IDs. One explicit continuation
produces one adapter request across the initial opening, service restart and
complete shutdown. The host identity and slot survive the first restart. A
full shutdown releases the slot. The next opening has a new host identity.
While an ordinary bridge remains connected, an internal resume can deliver
the same headers again by ID. Its private replay marker stays inside the link.
The old local journal and accepted receipt remain byte-for-byte unchanged.
A v1 client on the same pipe cannot list, load or submit a prompt during
an active v2 conversation. In `continue`, neither v2 client can request
a service receipt or send a Steer. These checks run after a restart.
[Separate pilot tests](native-steering.md#two-tabs-on-one-bridge) steer
both tabs after reconnect and the active tab after a neighbor unloads.

A second service started with `new` or `new-keys` has no selected root yet.
The surviving host can replay a buffered compatibility copy of the previous
input before any client arrives. This used to create a JSONL file even though
the service rejected a request to resume the old root. Every feed in this
isolated process now ignores compatibility copies from the outset. Client
access still requires the specific selected root. The tests inspect disk
after each service exit, including the run with no eligible reader.

With `new-keys`, a direct creator sent the same text three times on each
fixture. The first key was used twice and the second once. The adapter saw
three explicit calls and produced two input IDs. Both readers saw the same
two exchanges. The bridge could read the opening but could not submit a
key. With `new`, even the direct creator could send only unkeyed input.
After a service restart and again on an explicit read of the old root,
neither mode permitted a key retry. No service receipt was written.
The adapter host and service share no in-process objects in these tests.
The [competing input checks](native-mailbox-input.md) add a separate
queue client with its own database. They also exercise the bridge with a
manual copy of the exact letter. A direct client explicitly resubmits a
retained key on the same authorized opening. That request can insert new
input if the adapter forgets the key. All key submissions use scripted
agents.

The process fixture also pauses a call after the adapter has emitted the
input, on either side of the response. The test requests a graceful service
restart or kills only its own service process. The host survives in each
case. A stop before the response leaves the caller with an error. When the
client has already received the ID, the next replay returns that ID. In both
orders, each fixture received one call and the second reader saw the same
two messages as the original bridge. A history without a replay marker on
a fresh opening fails before sending any frames or enabling input.

A separate crash test interrupts a direct keyed submission after insertion
in the fixture but before its reply. The creator loses the connection.
The first replacement service starts with `new-keys`. It cannot open the old
root. A second replacement explicitly selects the root with `continue` and
recovers both messages. Both attempts to resubmit the key fail locally. The
adapter records one original request, one resume and no duplicate. These
checks cover service loss while the adapter still holds the key in memory.

The [live test](../tests/Gorynych.Tests/ClientV2FaceTests.NativeProcessLive.cs)
creates a dedicated session directly on the adapter with one short exchange.
It discovers it through an empty service, sends one continuation from the
stdio client and opens it twice more, once with the host retained and once
with a new host. A stdio observer records method names and the selected
root's traffic outside the service directory. Each client is compared with
the adapter before reducing headers and chunks by ID. The comparison covers
message kind, ID, content and replay markers. Status and usage notifications
can differ between subscriptions.

| Installed adapter | Client messages per completed view | Requests to the adapter through the service | Message and marker events matched per client across all openings |
| --- | ---: | --- | ---: |
| Codex ACP 2.17.0-gorynych.1 | 4 | 1 prompt, 3 resumes, 0 creates | 29 |
| Claude ACP 0.119.2-gorynych.2, Haiku | 4 | 1 prompt, 3 resumes, 0 creates | 25 |

The external seed request is separate from those counts. The first Codex
trace also recorded 20 list pages before the targeted early stop was added.
A second, read-only test starts from an empty directory, runs the installed
entry directly without the observer and keeps the stdio client connected
during a service restart. Both adapters restored the four IDs and texts
to the reconnected bridge and a new direct client. In this earlier test,
before the switch to a volatile catalog, the service database contained one
catalog entry. A search for the two
test words and four message IDs in UTF-8 and UTF-16LE found no matches in
the service directory, including logs and database files. No journal or
prompt receipt was created. This check covers the selected strings on disk
after shutdown. The test harness keeps its own separate recordings.

In the two read-only captures, each message header carried `content: []`
before its text chunk. The stdio client saw eight message events, then the
same eight on automatic reattachment, with one public replay marker in
total. Replacing the content by ID before appending each chunk left four
messages. The win-x64 Native AOT service reproduced this with the installed
adapters and a clean data directory for each session.

### Existing recordings across the process boundary

[Recorded process tests](../tests/Gorynych.Tests/ClientV2FaceTests.NativeProcessRecorded.cs)
run the same service, host and clients with a scripted adapter. The adapter
reads an existing recording in place. The tests compare the session address,
order and JSON of every published history update through the marker for
each address. The reference omits private cursor updates, strips action
capabilities and treats the child's current state separately from its
historical declaration. For complete histories the second reader joins
after the first opens. Both use a single upstream resume. These checks do
not send prompts.

| Recording | Input bytes | Stdio / direct updates | Result |
| --- | ---: | ---: | --- |
| Claude with a child | 4,705 | 18 / 18 | 8 root and 2 child history updates, two markers |
| Codex with a child | 6,605 | 26 / 24 | 12 root and 3 child history updates, two markers |
| Long Claude history with tools | 9,225,783 | 7,257 / 7,257 | 7,254 history updates, one marker, two current updates |
| Long Codex root export | 41,121,703 | 0 / 0 | Four children declared, only the root marker present |
| Same Codex export with a synthetic control | 41,121,703 | 16,453 / 16,450 | 16,442 history updates and five markers |

For the Codex tree, four root `session_info_update` notifications became
two for the joining reader. Applying those patches produced identical
current attributes. Usage, state and child links also matched. The long
Codex export is an incomplete fixture. Both clients tried opening it and
both failed before the first update.

In the paired control, the scripted adapter supplied just four extra
markers for explicitly empty child histories before the root marker. The
root file stayed unchanged. Both readers then received every root history
patch in order. The joining reader got two combined session information
updates and the current state. The first client saw four such updates,
a transient notice and the state. This isolates the missing replay markers
from the size of the input. It cannot establish the contents of the actual
child histories. The service never adds these four markers.

### Service storage after shutdown

The original baseline used a persistent service catalog. Each recording
started with an empty service directory. On Windows x64,
all five databases ended at 217,088 bytes each with one catalog row. The
sum of file lengths per directory, including logs, was about 249 KiB.
These are measurements of one fresh service per case. They exclude the
adapter's own files and the test recordings. They say nothing about peak
memory or disk growth across many sessions.

The standalone runtime repeats all five cases with no service database,
journal, mailbox, report directory or stored launch arguments. In the
Windows x64 Release repeat on 2026-12-29 each service directory contained
six files after shutdown. Their lengths summed to 4,561–4,606 bytes per
directory, including logs, under the same exclusions. The process test
scans every service file for message and tool call IDs
longer than ten characters in UTF-8 and UTF-16LE. It also checks for
journals and their sidecars at any address. A separate check on the five
recordings included shorter IDs and the first and last 64 characters of
each message or thought text block at least that long. The long Claude
recording had 964 message IDs and 1,272 tool call IDs. The long Codex
recording had 1,762 and 4,764 respectively. There were no matches. This
checks those byte sequences in the files left after shutdown.

## Reproduction

Run `dotnet test --project tests/Gorynych.Tests -c Release --filter FullyQualifiedName~NativeProcess`.
The live tests require explicit choices. They use the current user's own
installed packages and native configuration. No changes to the agent's
configuration or authentication are involved.

* Set `GORYNYCH_LIVE=1`, `GORYNYCH_LIVE_NATIVE_PROCESS` to one adapter and
  the matching absolute entry in `GORYNYCH_CODEX_DIALOGUE_ENTRY` or
  `GORYNYCH_CLAUDE_PROCESSING_ENTRY`. Filter to
  `NativeProcessExternalConversationLive`. This creates a real conversation
  and requests two short answers. Keep its temporary evidence directory.
* For subsequent checks use the same entry and `GORYNYCH_LIVE=1`. Set
  `GORYNYCH_NATIVE_PROCESS_COLD` to the evidence directory's 32-digit
  hexadecimal name under the temporary `gorynych-tests` directory and filter
  to `NativeProcessColdReadLive`. This test issues no prompts.
* For offline process checks, use `GORYNYCH_RECORDED_CLAUDE_TREE` and
  `GORYNYCH_RECORDED_CODEX_TREE` for directories containing `wire-1.jsonl`
  and `source-1.jsonl`. Use `GORYNYCH_BENCH_CLAUDE` and `GORYNYCH_BENCH_CODEX`
  for the two long recordings with `session-id` and `resume.jsonl` described
  in [the integration notes](native-session-integration.md#two-clients-on-long-recordings).
  Leave `GORYNYCH_LIVE` unset for this run.
* To use an isolated publish, set `GORYNYCH_TEST_NATIVE_EXE` to that service
  executable. The client and server must both use this build.

Only disposable test sessions are covered here. The experiments establish
the behavior of normal restart and explicit replay for these short exchanges.
They do not establish crash durability at acknowledgement, recovery of all
background work, prompt key ownership after reopening, or support for every
adapter feature. This remains a test profile with no deployment.
