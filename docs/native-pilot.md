# Isolated multi-session pilot (#207)

This profile combines [multi-session discovery](native-multi-session.md)
and [plain text submission](native-process-integration.md) on one hosted
ACP v2 connection. It is an experiment with a dedicated pipe, directory
and adapter. By default this profile has no peer tools. A separate
[coordinator experiment](native-peer-resume.md) enables them for
explicitly selected roots.
See the [daily pilot TODO](native-pilot-todo.md) for the switch to two
existing sessions and the deferred migration work.

## History

The pilot [streams adapter replay](native-streaming.md) through a bounded
transfer buffer. A late reader can need another full resume from the
adapter. While the adapter is busy, a reader needs the complete opening
to be available on the current connection. If it has left the buffer,
the new reader must wait for a safe resume.

## Access

Start the [isolated process](native-process-integration.md#activation-and-ownership)
with `--native-test-mode pilot`. Repeat `--native-test-write-root ID`
for each existing dialog that can receive text. Repeat
`--native-test-root ID` for each additional viewer. The two sets must be
disjoint. IDs are opaque and case sensitive. An ID in neither set stays
outside the selection even when the adapter lists it in the same folder.
Changing a bridge argument cannot reconfigure an existing service.
Keep the same selection on all launchers for that pipe.

The selection grants access to a dialog on this service. Each connection
still needs its own successful [active session](https://agentclientprotocol.com/protocol/v2/session-setup).
The adapter can further restrict input. An interactivity update from a
writable session cannot unlock its neighbor. A viewer cannot submit,
cancel a turn or answer a permission request. The test service only accepts
unkeyed [text prompts](https://agentclientprotocol.com/protocol/v2/prompt-lifecycle).
The response carries the ID assigned by the adapter. A missing reply
never triggers an automatic resend. A root, an entity kind and an ID
identify one visible message. Its text or ID alone cannot do so.

## Closing a tab

The pilot checks the current reader's state again before translating
[close](https://agentclientprotocol.com/protocol/v2/session-setup)
into a cancellation. A confirmed idle writer with no outstanding prompt,
question or uncertain submission needs no extra `session/cancel`.
The service still withdraws the closing client's access and closes the
session upstream when the last reader releases it. Closing an active
writer forwards the cancel and waits for the terminal state. An explicit
cancel from a writer still reaches the adapter.

To check the [ten-minute idle timer](native-process-integration.md#disconnect-and-idle-unload)
on a created tab, run the following in a fresh PowerShell session. The
test keeps another tab active through a bridge, restarts the service
after the automatic unload, then explicitly reopens the created tab.

```powershell
$env:GORYNYCH_TEST_NATIVE_IDLE = '1'
dotnet test --project tests/Gorynych.Tests -c Release --filter 'FullyQualifiedName~NativeProcessIdleUnloadAtThePilotHost'
```

## Keeping an adapter stopped

An offline management stop applies to the whole adapter. The separate
user and parent holds on individual sessions belong to coordination.
A new data directory has no knowledge of the previous directory's holds.

The [offline stop test](../tests/Gorynych.Tests/ClientV2FaceTests.NativeProcessMaintenance.cs)
initializes a private pilot directory and shuts its service down. It
runs the normal `stop --agent` command with that directory and its own
pipe. The service and a fresh bridge must still refuse work after a
restart, including a list or a resume that would launch the adapter.
A client cannot lift this stop through the pilot's restricted ACP channel.
The test closes the bridge and shuts down the private service before
running `start --agent` against the same directory. The next explicit
resume may then start the adapter.

An offline `stop --all` also blocks a pilot bridge from launching a service.
To test selective recovery, keep the same private pipe and directory
and run `start --agent` for one adapter while the service is down. Check
that the other adapter remains stopped. Let the original pilot launcher
supply its explicit arguments on the next start. The bridge can do this
for a profile without peer pins. A profile with pins needs the directly
launched pilot and fresh authorization of the peer connections.

Avoid `start --all` for an offline pilot. That command starts a service
from the remembered options. The pilot deliberately leaves its selectors
and peer pins out of that file. A blocked pilot bridge suggests a
selective release on the original pipe and data directory. The ordinary
bridge keeps its existing instructions.

Check `maintenance.json` separately from the native session history when
planning a switch. A missing, unreadable or malformed file cannot prove
that a previously stopped adapter is available. Verify the stopped set
in service status before connecting a writer. This check covers a
deliberate offline release in the test directory. Online management
through an active pilot, per-session holds and cross-machine delivery
remain separate acceptance work.

## Rehearsing a return to the stored service

The [rollback probe](../tests/Gorynych.Tests/ClientV2FaceTests.NativeProcessRollback.cs)
uses only synthetic sessions. It starts the ordinary storage path, the
pilot and a restored instance sequentially, with three private data
directories and three different pipes. An independent scripted adapter
keeps the native history across all three instances. The original and
restored instances use the same test binary with SQLite available.
As in the [switch rehearsal](native-switch-rehearsal.md), the ordinary
phases can also use an isolated copy of a previous service binary selected
by `GORYNYCH_TEST_ORDINARY_EXE`.

* Open two roots with identical first inputs and different replies.
  Use the same idempotency key and prompt on both. Retain the service
  receipt for each address.
* Close the stdio bridge first. A surviving bridge can start the old
  service again. Wait for the service and its host to exit and verify
  the old pipe is gone. Check the clean-exit marker, copy the stopped
  directory including the database and journal into a protected folder
  and compare the file names and bytes.
* Open the same two roots on the pilot. Verify refusal of the old key.
  Submit a new ordinary prompt to each root and one Steer to just the
  first. Confirm no writes to the original or the offline copy.
* Stop the pilot in the same order. Restore into an empty directory,
  compare files before starting, then reopen both roots. The original
  journal supplies four messages before each replay marker. Keep the
  first reader attached through the background open. Compare all
  messages by role and full text in order, and check the new suffix
  by native ID as well. The first root gains three messages, the second
  gains two. A second reader must get all seven and six messages before
  its respective marker. Repeating each old key must return the old
  receipt for that root without an extra prompt to the adapter.

The ordinary phases also passed on Windows with a private copy of
`a04c1a71`. Each backup had 19 files. Both profiles retained distinct
receipt IDs for the same key on two different roots. The second reader
saw all messages and the old keys triggered no extra native input.

These synthetic checks cannot certify a switch involving actual work.
In particular, count `handoffUncertain` separately. The [held message
control](native-switch-rehearsal.md) has one pending letter and one
uncertain handoff already marked `delivered`.
Never restore a native harness history to the time of the service backup.
Reconcile all inputs received since the copy against each root's current
history. Treat missing evidence as unresolved and avoid automatic retries.

## Replacing the last reader

A client can leave without closing the session. A pending question or
a background job may keep the host and the stream alive. A different
client must finish its own `session/resume` before it can act. On a
published pilot writer that reader can answer the pending question.
It can send ordinary text once work and adapter restrictions allow it.
The earlier reader contributes no permission to the next one.

The [reconnection tests](../tests/Gorynych.Tests/ClientV2FaceTests.NativePermission.cs)
disconnect the only reader with a question outstanding in `idle`,
`running` and `requires_action`. The replacement sees the tool before
the replay marker and the current state after it. The adapter receives
one explicit answer. In a separate case the adapter holds a write
restriction while the reader changes. Even an idle session stays
read-only until the adapter explicitly permits input. The standalone
`new` and `new-keys` profiles still retire their original grant. No
profile restores key authority from a replay.

The [process test](../tests/Gorynych.Tests/ClientV2FaceTests.NativeProcessPilot.cs)
replaces a direct client with a bridge while a tool and its terminal
are running. For both an existing and a newly created dialog the next
client observes the original work finish and can send one more prompt.
The adapter receives no additional resume or cancel for this handoff.

## Creating a tab

An empty selection supports starting from scratch. A successful
`session/new` adds an editable root alongside the selected tabs. The
limit is eight roots including viewers and creations. Closing a tab leaves
it in the selection. An unanswered creation reserves space until the
service exits. A ninth creation is refused before dispatch. The service
checks capacity again after attaching to a returning host, whose inventory
can fill the last available slot. A returned ID already used by another tab
cannot grant access, including an unopened viewer. The adapter-facing
reader checks the ID against its live roots and child addresses before
registering the new root. A duplicate child ID must leave the parent
connected and able to announce that child again. The reader also records
the response position before any subsequent live notification.

The adapter connection remembers IDs from completed pilot
[`session/list` pages](https://agentclientprotocol.com/protocol/v2/session-list)
before the service filters them. If a later `session/new` returns one of
these IDs, creation fails before the reader registers it. The check never
grants access. It takes a snapshot before dispatch because a concurrent
list may already include the new dialog. The private request marker
stays inside the host link.

Only the IDs are retained, up to 65,536 distinct values and 64 MiB of
UTF-16 text. Overflow disables further creation on this connection while
browsing remains available. Replacing the service keeps the check on a
surviving host. Losing the adapter connection clears it. No extra list
is sent. The adapter must supply a fresh ID even when no listing preceded
creation or an older dialog never appeared in a requested page.

The creator can submit as soon as its answer has reached the wire.
Other clients discover the new root through an `added` notification
or a later list. The service publishes only after writing the answer
and activating that reader. Existing tabs remain usable while creation
is pending. Concurrent creation requests can be refused. The profile
accepts one absolute workspace and an empty MCP server list for each
new tab. It never gives a new tab ownership of idempotency keys.

The empty-selection test uses the same bridge to create eight dialogs and
close six. Two dialogs receive the same input and have identical message
IDs. After a service restart or crash the two open tabs resume on the
original host. The other six remain listed. A closed tab cannot accept
input until it has been opened again. The test reopens one of them
explicitly and verifies that the adapter saw exactly three resumes, four
prompts, eight creations and no cancellations.

## Restarting a service

A bridge repeats the original selection on reconnect. An isolated
adapter host can remember additional published IDs for that selection
in memory. It pairs an actual `session/new` response with a confirmation
from the same conductor connection after writing the response to the
creator. The private control stays inside the host link. No input,
key, session history or launch rights are written to service storage.

On reattachment only the same adapter and the same two sets of IDs
qualify, including the distinction between viewer and writer. The
host reports the confirmed additions as part of its private inventory.
The client still reopens each tab and verifies a fresh replay for an
idle root. Neither a new host nor changing a writer into a viewer
restores the additions. To open a previous creation after losing both
processes, select its ID explicitly with the required access. No retry
is sent to reproduce an earlier input.

After the first successful publication the host also checks the original
selection before accepting another creation. A service can explicitly
select a previous creation for viewing without gaining permission to
extend the host's old group of grants. Start a fresh host to change that
group. Returning the same IDs in a different order leaves it unchanged.

The host bounds the `session/new` response at 512 KiB, including its
private metadata. An oversized result or a failed response write cannot
create a visible entry. The adapter may already have created a dialog.
The service neither deletes it nor repeats the request. History travels
in separate notifications. For `session/resume` this response budget
only determines whether the host can reuse the reply after a restart.

## Reconnecting during an approval

A surviving host can have an unanswered permission request by the time
it reconnects. A request tied to that returning turn waits for adoption
to finish before checking the selection. Downstream approval still
requires a current writable reader on that same route. A different
owner, a viewer or a lost opening cannot answer on its behalf.

A created tab has no upstream replay marker. The host can keep the
bounded opening reply with its original ingress boundary, even at
position zero. It must still be able to read the entire interval, through
the response and all the way to the current tail. On reconnect the
reader receives a snapshot with its own replay boundary. This does
not give it the creator's credentials.

A pending approval can prevent the adapter from reading a fresh
`session/list` or `session/resume`. The bridge may ask for an idle tab
first. In this case the service uses its previous workspace and opening
on that same host. The host verifies the outstanding neighbor's exact
turn, the original connection loss and the idle tab's own retained
opening at takeover. A gap or a later reopen invalidates the proof.
After a normal idle restart the service still asks for fresh history.

The host also sends a background snapshot during takeover. This can
precede confirmation of the pilot selection. The service temporarily
keeps the busy IDs on the returning connection and applies them only
to selected tabs. For an idle neighbor, the host requires both retained
openings and a current background hold on the busy root. A replacement
host, a later opening or a gap in either interval invalidates that path.

The scripted check holds one original question open across service
replacement. The two other tabs return without another request to the
blocked adapter. The bridge delivers one explicit choice. An observer
sees its result, and subsequent inputs can run on both writable tabs.
The background check instead leaves a tool and terminal active after
the turn ends. Both readers see the same terminal finish after graceful
service replacement or a crash. Neither case sends a new prompt to
recreate the job.

The [process tests](../tests/Gorynych.Tests/ClientV2FaceTests.NativeProcessPilot.cs)
use both adapter names with a [scripted ACP agent](../tests/Gorynych.FakeClaude/NativeProcessPilot.cs).
Two editable roots and a viewer have the same starting question and
message IDs. Two connections take turns sending identical input.
Closing a tab withdraws that connection's access while the other client
keeps reading and writing its own active sessions.

## Continuing a recorded dialog

[NativeProcessRecordedPilotPair](../tests/Gorynych.Tests/ClientV2FaceTests.NativeProcessRecorded.cs)
opens an existing long history alongside a different recorded dialog with
a subagent. For each profile set `GORYNYCH_BENCH_CLAUDE` or
`GORYNYCH_BENCH_CODEX` to a directory with `resume.jsonl` and `session-id`.
Set the matching `GORYNYCH_RECORDED_CLAUDE_TREE` or
`GORYNYCH_RECORDED_CODEX_TREE` to a directory with `wire-1.jsonl` and
`source-1.jsonl`. Run the following in a checkout with the offline fixtures.

```powershell
dotnet test --project tests/Gorynych.Tests -c Release --filter 'FullyQualifiedName~NativeProcessRecordedPilotPair'
```

The bridge and a direct client open opposite tabs first, then inspect each
other's history. The tests compare the projected patches and their order
up to every address's replay marker. They compare the resulting session
attributes after the marker. Only then does one client submit a fresh
unkeyed prompt. Both readers must see the same adapter ID, address, text
and reply. The scripted agent appends to its own disposable file.
The recordings are read-only inputs.

In the Claude pair either recording can take the new input. The long
Codex recording lacks markers for four announced children. The client
receives a prefix followed by an error. It cannot submit input on that
opening. The other tab stays writable.
A separate control supplies four explicitly empty child histories in
the scripted agent and checks that both tabs open. This control cannot
establish what the missing children actually said.

## Reproduction and limits

For a short exercise with a bridge and a scripted adapter, run
[the four-tab check](native-gui-integration.md#quick-bridge-check).

Run the [transport and mailbox checks](native-mailbox-client.md#reproduction)
to exercise the pilot first without a runtime SQLite library, then run
the separate queue cases. A [restarted queue](native-mailbox-recovery.md)
can use an explicitly authorized pilot tab to send one previously
unstarted letter. The same rule applies to a [tab created before the
restart](native-mailbox-recovery.md#mail-to-a-created-tab). Losing the
host also requires the user to select that tab again. The
[delegation test](native-delegation-client.md) adds an independent
coordinator and retained report. Both use direct client connections.
Neither the editor bridge nor an ordinary pilot opening grants access
to the peer tools.

For just the pilot on a managed build, run the following command at the
repository root.

```powershell
dotnet test --project tests/Gorynych.Tests -c Release --filter 'FullyQualifiedName~NativePilot|FullyQualifiedName~NativeProcessPilot'
```

The [editor fixture](native-gui-integration.md#pilot-tabs) has two writers,
a viewer and a fourth, unselected dialog. The tests exercise one adapter
per service. They make no claim about model execution, native disk
durability, recovery of lost keys or a general rollout. A separate
[Steer test](native-steering.md) covers a correction during a running
turn in an explicitly writable pilot tab.
