# SQLite cut installation probe

[NativeCutStorageTests](../tests/Gorynych.Tests/NativeCutStorageTests.cs)
runs against temporary databases using the experimental SQLite patch store
on top of `032d359`. No production path, schema migration or shared interface
changes. The test producer knows the complete text of one root and one child
from creation. It serializes capture with input. A history replay, an opaque
read cursor and a gap high-water mark cannot supply that guarantee on their own.

## Transaction

A test-only route authority writes a fresh attachment token and connection
for the selected scope. The installer acquires an immediate SQLite transaction,
checks this binding, compares the stored checkpoint with the caller's expected
checkpoint and rejects regression on the same connection. A different
connection can begin at a smaller position only with current source evidence.
The installer replaces the base, removes the obsolete test tail and writes
the new cursor in the same commit. Production retention is undecided.

Repeated delivery of the installed cut with byte-identical frozen state
returns unchanged even if the tail has since advanced. Different bytes at the
same cut conflict. A production producer needs stable state serialization or
a stronger identity rule. A read transaction loads the base and tail together.

## Observations

- Patches produced between capture and installation survive a fresh pull.
  Applying them to the stored base yields the same root and child text as
  uninterrupted production, including repeated identical chunks.
- If those patches were evicted, the next read reports another gap. No cursor
  advances until another complete cut is installed.
- An injected checkpoint failure after tail deletion rolls back base, tail
  and cursor together. A lost commit reply can be retried without clearing a
  newer tail. Another adapter using the same root remains untouched.
- A competing advancing patch commit and replacement from the same expected
  cursor cannot both win. Refreshing expected cannot authorize an older cut.
- Reattaching to the same connection can leave the cursor unchanged.
  In the first experiment (`079d38b`) cursor comparison alone allowed a
  previous attachment to commit. The same test now rejects both stale
  writes, even a duplicate cut with an identical payload.

## Route changes

The [experimental route owner](../src/Gorynych.Service/SqliteNativeIngressStore.Route.cs)
uses one row per local adapter and root. The commit of a route change is
the ordering point. A writer that commits first keeps its progress. A writer
that reaches the transaction after the change must present the new binding.

1. Prepare one change with an expected predecessor token, fresh token and
   upstream connection. Revocation uses a fresh token with no connection.
   Only a never-registered scope accepts an absent predecessor. Old
   unbound test callers work only until the first registration.
2. Compare the predecessor inside an immediate transaction. On uncertain
   I/O, reread the binding. Retry the same decision with the same token.
   A stale registration or revoke cannot replace a successor. Never refresh
   the predecessor of an old decision.
3. Bind a writer to that token before pulling from the selected link. Both
   the patch transaction and test installer check token and connection
   inside their writer transaction before accepting even an unchanged result.
   A response cannot register itself. After conflict, discard it and pull
   again through the current attachment.

[Route tests](../tests/Gorynych.Tests/NativeRouteFenceTests.cs) cover
concurrent registrations, failed rotation, delayed revocation and retries.
The [host handoff test](../tests/Gorynych.Tests/ClientV2FaceTests.Runtime.cs)
reopens SQLite with the upstream host still running. After rotation the old
writer conflicts and the current writer persists the unconsumed suffix once.

## Binding a diagnostic writer to a host attachment

[NativeWriter](../src/Gorynych.Service/AgentHost.NativeWriter.cs) reserves
one diagnostic reader per root on an AgentHost. The caller supplies the
expected predecessor token for this decision. The selected private link must advertise
a nonempty upstream GUID in its negotiated native read handshake. A legacy
link without that identity cannot open a diagnostic writer. No pull is needed
for registration. Every response, including a gap, must match the advertised
GUID. The normal host route stays available.

The writer becomes available after SQLite accepts the change and a final
check under linksGate confirms the reservation. Closing or replacing the
route cancels the reservation even when the same link later reopens the
same root. Removal signals asynchronous cleanup. Registration must finish
before cleanup can revoke its token, including when its outcome is uncertain.
No database work runs under linksGate. Observe Completion or await disposal
to detect a failed revoke. On I/O failure reconcile the durable route before
making another decision.

SQLite orders commits with revocation. A batch that passed its local check
can still commit before revocation wins the transaction. Once revocation or
replacement commits, the old token cannot commit even with the same GUID
and checkpoint. The [same-link test](../tests/Gorynych.Tests/ClientV2FaceTests.NativeWriter.cs)
holds a response across that boundary. The restart test exercises automatic
revocation and fresh registration while the host stays alive.

## Background capture experiment

Enable `--native-capture` or `"nativeCapture": true` only for an
isolated service with its own pipe and data directory. This opt-in flag
changes launch arguments for hosted upstream v2 adapters. New hosts keep
a window of 4,096 entries or 4 MiB per connection, whichever fills first.
Older hosts without a negotiated connection ID are skipped. The conductor
continues to use its normal journal for replay and recovery.

[Discovery](../src/Gorynych.Service/Conductor.NativeCapture.cs) scans once
per second and starts at most one new root per adapter per scan, up to 16
active readers overall. Short-lived routes can be missed. Each route gets
one attempt until it is removed. Look for `native capture` in the service
log for starts and stop reasons. The first eligible route creates
`native-capture.db` in the service data directory. This file contains
conversation content, including tool inputs and outputs. Session deletion
does not purge it. Keep the directory private. Shut down the isolated
instance before copying or retiring the entire capture, including any WAL
and shared memory files. Remove the flag or settings key before relaunch,
especially before running an older build. Hosts must exit to release
their retained windows.

The owner transfers each writer to NativeWriter.RunAsync. The first pull is immediate. Each later pull waits for the previous
commit and a one-second pause. Each unchanged result doubles the pause
up to five seconds. A commit resets it. The request timeout is ten seconds. The worker runs off the RPC reader.
Cancellation wakes an idle worker and route removal interrupts the pause.
A pull already in progress has a cooperative timeout. Synchronous SQLite
work can finish after cancellation, so always reread the durable checkpoint.

Await the worker task to observe its stop reason and completion of revocation.
A gap without a confirmed observation boundary, conflict, failed response,
timeout or capacity stop ends this attempt.
Other I/O failures fault the task. The worker never selects another route,
raises its budget or installs a base. After a stop the owner must reconcile
the route and explicitly start another attempt. The host may have evicted
the missing range in the meantime.

The experimental default is 256 MiB per database. Use the same budget for
all writers opening that file. Inside the immediate transaction, check
page_count times page_size after registration or the entire batch and
before commit. This counts allocated pages across roots, including indexes,
free pages and schema. An over-budget transaction rolls back without
trimming earlier rows or advancing the checkpoint. Schema bootstrap and
revocation are exempt so cleanup remains possible. The budget limits the
committed database image. Temporary writes, WAL and shared memory need
additional disk space. The separate test-only base installer is outside
this experiment.

[Worker tests](../tests/Gorynych.Tests/ClientV2FaceTests.NativeWriter.cs)
cover capacity, reopen with a larger budget, cancellation, detach and gap.
[Storage tests](../tests/Gorynych.Tests/SqliteNativeIngressTests.cs) race
two roots for space that fits just one batch. Disk headroom monitoring and any public InstallBase API remain out of scope.

## Local pilot, 2026-12-25

Phoenix-PC, Release build, separate Windows pipe and data folder per run,
hosted codex-acp 2.17.0-gorynych.1, two short prompts per verification
session, no tools. The bridge used ACP v1 and the upstream host negotiated
v2. With capture off no diagnostic database appeared.

Both verification sessions stored 23 patches through position 23. Ordered
agent chunks reproduced both client responses exactly. Both databases
occupied 248 KiB including schema for approximately 3.7 KB of patch JSON.
After graceful shutdown both route tokens were inactive. This measures a
small initial database and says little about sustained growth or gap rates.

In separate 15.3-second idle samples after one prompt, cumulative CPU time
across the three persistent Gorynych processes (service, host and bridge)
increased by less than timer resolution with capture off, 0.344 seconds
with a fixed one-second interval and 0.141 seconds with adaptive polling.
Only processes present at both sample boundaries were counted. The final
sample overlapped other tests. This is a smoke measurement, not an isolated
benchmark. A second prompt after idle was captured successfully. Measure
several active roots and large tool results before wider use.

## Working host observation, 2026-12-25

On Phoenix-PC with build 47bc336 the first four readers all stopped with
Gap. The control reader had stored 12 rows. A different root logged a
6,297,592-byte replay 126 ms before the control reader stopped. Another
reader stopped after a 5,750-byte replay. These are service replay sizes
before trimming. They are not measurements of the host window. The pilot
does not report individual gap reasons, so timing alone cannot establish
the cause of each stop.

[Root-aware coverage](session-runtime.md#which-evictions-affect-a-reader)
isolates unrelated losses. It does not repair a resume boundary or recover
an evicted base. For the next pilot, correlate the service stop with the
host gap reason. Report resumed sessions separately from new roots. Any
future diagnostic recording of a suffix without a base must explicitly
identify its incomplete coverage and stay outside recovery checkpoints.


## Observing a partial tail after resume

Only the opt-in background reader can switch to this mode. The strict
reader still reports a gap. The source follows the ACP v2
[per-session replay boundary](https://agentclientprotocol.com/protocol/v2/session-setup).
The host tracks up to 256 root markers with IDs up to 512 UTF-16 code units.
The history itself may already have left the bounded window.

1. Start a new marker before requesting full resume. Remember the exact
   stream position of the root's replay_complete. Ignore child completions.
   A second root completion invalidates the observation. The resume must
   also succeed. Closing or superseding the route invalidates the old marker.
2. On the existing private host link, optional fields in
   `_meta["gorynych/nativeRead"]` convey `resumePending` on a gap or
   `diagnosticAfter` on a confirmed segment. While pending, retry within
   the same attempt timeout. Without evidence, stop on the gap as before.
3. Pull again from the exact replay boundary or the durable end of that
   same diagnostic segment. This includes live updates between the marker
   and the resume response. Never skip to the gap response position. A
   further loss in the required suffix stops capture until a new confirmed
   resume or a new attachment can establish coverage.
4. Store one ordered JSON array per batch in `native_diagnostic_tail`.
   Every row has `incomplete=1`. Group by adapter, root, connection GUID
   and resume_position. Sort batches by next_position within this group.
   after_position must match the preceding end, starting at resume_position.
   The first batch may be empty. A repeated unchanged end adds no row.
   A new replay on the same connection starts a distinct segment.

The transaction checks the route token, connection, expected segment end
and database budget. It never writes native_checkpoints or native_patches.
The ordinary SQLite writer rejects batches carrying a diagnostic boundary.
No segment authorizes base installation, recovery, delivery or execution.
The records describe observed patches, which may depend on missing history.

In an isolated Phoenix-PC run with codex-acp 2.17.0-gorynych.1, the first
turn left 12 ordinary rows and checkpoint 12. After a full service and
host restart, session/load returned the first answer. The new connection
reported gap position 15 with replay_complete at 6. Three diagnostic
batches reproduced only the second answer exactly. The original GUID,
checkpoint and ordinary row count remained unchanged. This measured one
short conversation. [Tests](../tests/Gorynych.Tests/NativeIngressTailTests.cs)
also exercise replay larger than the window, missing or duplicate markers,
stale tokens, restart and capacity rollback.
