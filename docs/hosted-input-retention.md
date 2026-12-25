# Hosted input retention experiment (#207)

This supplements [submission evidence](submission-evidence.md). The queue is
an isolated experiment. No production face uses it. The proposed disposition
and deletion rules below have no implementation yet.

## What survives today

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

## Proposed ownership and release rules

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

Dismissal needs a durable disposition separate from delivery state. Compare
the incarnation, actor authorization, revision and attempt in one transaction.
Publish removal only after commit. A stale action must never remove a newer
revision. A delayed non-injection must not resurrect an editable entry with
an empty body. Keep unresolved queued starts fenced independently of the
visible pending list.

A restart after dismissal must reconstruct no pending item and reject the
same pending ID and retry digest. A late matching proof may settle the
receipt without showing the body again. Apply the same source, attempt and
native ID checks in either arrival order. Duplicates must not extend expiry.
Test both orderings of dismissal versus proof, transaction rollback, stale
routes and a crash between commit and notification before exposing dismissal.

Permanent deletion requires fencing the specific incarnation against new
writes before removing bodies, attachment references and dependent receipts.
Purge only after no retry can target that incarnation and no independent
coordination obligation needs the evidence. Keep sibling and replacement
incarnations intact. Closing, reconnecting, archiving and trimming history
do not establish permanent deletion.

## Before activation

Separate visible payload counts and bytes from compact receipt capacity.
Reserve receipt space at admission so a full queue can always settle existing
work. Bound early candidates separately. Apply per-chat limits within a global
cap and expose occupancy, oldest unresolved age and rejected admissions by
reason. Reject new work before dispatch at capacity. Never silently evict an
unresolved attempt or turn age into delivery evidence.

Dismissal alone cannot bound the number of unresolved receipts. Until an
owner guarantees a finite retry horizon or irrevocably retires an incarnation,
budget exhaustion remains possible. Measure actual arrival and settlement
rates before choosing quotas. First validate cold resume, explicit dismissal,
late proof and permanent deletion on the isolated queue.
