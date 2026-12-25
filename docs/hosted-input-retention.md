# Hosted input retention experiment (#207)

This supplements [submission evidence](submission-evidence.md). The queue is
an isolated experiment. No production face uses it. The [SQLite implementation](../src/Gorynych.Service/SqliteInputQueue.Retention.cs)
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

Retire(chat) inserts a permanent fence and removes that incarnation's head,
inputs, proofs, source bindings, early observations and dismissal markers
atomically. It returns false for a repeated retirement. Even a previously
opened queue cannot create new input for a retired incarnation. The owner
must stop admission, drain in-flight dispatch and resolve independent
obligations first. Closing a connection, archiving, trimming history or
calling SessionStore.Remove alone does not retire the chat. The queue
manages envelope bytes only. External attachment lifetime belongs to the
owner.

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
