# Hosted input retention experiment (#207)

This supplements [submission evidence](submission-evidence.md). The queue is
off by default. The [local ACP v2 experiment](session-runtime.md#local-acp-v2-pending-steering)
can enable it for self-contained text Steers. The [SQLite implementation](../src/Gorynych.Service/SqliteInputQueue.Retention.cs)
and [tests](../tests/Gorynych.Tests/SqliteInputQueueRetentionTests.cs) operate
only on the internal queue.

## Baseline before dismissal and retirement

[HostedRetentionTests](../tests/Gorynych.Tests/HostedRetentionTests.cs) uses
the SQLite queue at aeaa67a with a simulated clock. For the two full budget
cases set GORYNYCH_RETENTION_PROBE=1 and select HostedRetentionTests in the
Release test executable. No harness, credentials or live database are needed.

| Experiment | Observation |
| --- | --- |
| Claim or hand off a Steer, reopen after 365 simulated days | The body and original attempt survive. A second claim fails. The reserved bytes prevent a different chat from queuing input at capacity. |
| Supply a matching late processing fact | A claim still needs its matching handoff. Once both facts exist, the body clears immediately. The pending ID stays reserved for 24 hours from settlement. |
| Remove an ordinary SessionStore record and reopen | The old incarnation still owns its Handed body. A new incarnation cannot see it but shares its budget. |
| 32 Handed entries of 1 MiB each | An unrelated one-byte entry fails at the byte limit. |
| 4,096 Handed entries of 32 bytes each | An unrelated one-byte entry fails with just 128 KiB of bodies. |

The full runs distribute entries across 32 incarnations at one per simulated
hour, reopen after another year and check rollback. These are capacity probes,
not throughput estimates. The limits apply across the database. Body bytes
exclude identifiers, external attachments, SQLite pages and WAL. Clearing an
envelope does not guarantee physical file shrinkage or secure erasure.

The live Haiku run recorded in session-runtime.md at 4510325 observed four
Consumed entries across a planned restart and two Handed entries after
cancellation. A timeout, host loss, cancellation or idle transition alone
cannot settle an individual attempt. A producer without individual processing
evidence can leave every accepted Steer in Handed.

## Ownership and release rules

Coordination owns the submitted revision, ordered blocks, options, attachment
references, raw order and disposition. Runtime supplies correlated evidence.
A face reconstructs visible pending input from Coordination after restart.

| State or action | Body obligation | Retry and proof obligation |
| --- | --- | --- |
| Editable | Keep until edited, removed or claimed | Require the current revision for a change. |
| Claimed, including a lost reply | Retain unchanged for resume | Never dispatch a recovered claim. Only a definitive non-injection can release the matching Steer for retry. |
| Handed without proof | Retain unchanged for resume, including after idle | Keep the original attempt. No edit or automatic resend. |
| Consumed or definitively Dropped | Release the queue's body and attachment references atomically with settlement | Keep the compact receipt for the existing 24-hour window. Surface a definitive failure to the caller. |
| Explicit dismissal of an unresolved Steer | After authorized confirmation, remove it from pending and release the body if no other obligation needs it | Preserve the unresolved state, identities, digest, source, native binding and early proof candidates. Dismissal neither cancels delivery nor grants retry. |

Dismiss(chat, actor, revision, attempt) checks the stored actor, revision and
attempt inside one write transaction. The caller must authorize the actor
and obtain explicit confirmation. A matching replay returns true even after
a late proof until the receipt expires. If settlement wins before the first
dismissal, dismissal returns false. A subsequent definitive PromptRequired
for a dismissed claim records Dropped. A lost reply leaves Claimed intact.
Queued starts remain fenced and cannot be dismissed this way.

Read(chat) lists visible items. Read(chat, true) includes dismissed entries
with Dismissed set and any unexpired terminal receipts. Read(chat, out head)
returns visible items and the last steering revision in one snapshot. A
single-slot mirror shows only that revision if visible. The head survives
an edit to queued input, removal, dismissal and receipt expiry. An existing
database without a recorded head returns null until a new Steer revision
commits. Never infer the head from surviving rows. Older experimental readers
do not know how to hide dismissed entries. Use matching readers on this DB.

## Permanent retirement

[The dispatch barrier](../src/Gorynych.Service/SqliteInputQueue.Drain.cs)
coordinates services sharing a local database. The owner chooses an exact
root, session and incarnation. Ordinary disconnect, archive, history trim
and SessionStore.Remove alone do not retire it.

1. At the irreversible decision call BeginDrain(chat). It returns true for
   the first transition only. The SQLite write serializes with Set and
   TryClaim. After commit neither new submissions nor new claims can win.
   Earlier claims may still send and settle. IsClosing includes retired chats.
2. Await DrainAsync(chat, ct) outside lifecycle locks needed by dispatch.
   This also starts the drain if needed. The hosted dispatch path holds a
   shared file handle through validation, claim, external I/O and settlement.
   An exclusive open proves that earlier dispatches have exited. Persist
   this observation before returning. Waiting holds no SQLite transaction.
   Cancellation never reopens admission. A cancelled wait can be retried.
3. Check independent obligations before calling Retire(chat). A successful
   drain proves dispatch has exited, even if its answer was lost. It cannot
   establish provider completion. Late evidence may still settle before
   retirement. If the owner needs an outstanding result it must retain the
   incarnation. Retire returns false without a completed drain or if already
   retired. It atomically replaces the drain with a permanent fence and
   deletes that incarnation's inputs, mirror head, proofs, source bindings,
   early observations and dismissal markers. The owner handles attachments.

ClosingChats(prefix) returns both waiting and drained incarnations until
retirement. The prefix is literal and case sensitive. On startup the owner
must verify the identity and deletion decision, repeat the wait and check
its obligations. Discovery cannot recover a crash before BeginDrain commits.
The lifecycle owner must retain the incarnation across that boundary.

All dispatchers must participate in this protocol and use the same local
database path with OS file sharing locks enabled. Keep the empty lease
file in the adjacent .hosted-dispatch directory stable. Removing or replacing
it while a process may hold a handle can split the lock. Process termination
releases handles without expiring any attempt or changing delivery evidence.
A stale dispatch that acquires a handle after the exclusive check still has
to pass the durable admission gate.

[Barrier tests](../tests/Gorynych.Tests/SqliteInputQueueDrainTests.cs)
cover two dispatchers, cancellation, recovery, competing owners and forced
termination of an isolated test worker while holding a claim.
[Hosted dispatch tests](../tests/Gorynych.Tests/ClientV2FaceTests.HostedInput.cs)
exercise a delayed injection, loss of the host and a failed settlement
through a conductor restart.

## Experimental budgets

| Resource | Database | One root, session and incarnation |
| --- | ---: | ---: |
| Visible entries | 4,096 | 1,024 |
| Envelope bytes | 32 MiB | 8 MiB |
| Reserved receipt slots including active entries | 8,192 | 2,048 |

Each entry reserves a receipt slot at Set. Overflow rolls back the edit and
the mirror head before dispatch. Settlement requires no additional slot.
Dismissal releases only visible capacity and bytes. Early observations retain
their independent limits of 64 candidates per attempt and 4,096 total.
Heads and retirement fences are outside these budgets. A fence remains
necessary while a stale caller can address a retired incarnation.

## Before activation

Validate caller authorization, release of attachment references and recovery
after commit before client notification. Measure admission failures, actual
settlement rates and age of unresolved work before choosing production quotas.
Dismissal alone cannot bound the number of unresolved receipts. Until an
owner guarantees a finite retry horizon or permanently retires an incarnation,
budget exhaustion remains possible.
