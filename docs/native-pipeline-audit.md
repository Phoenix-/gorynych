# Native ACP v2 read readiness (#207)

26 December 2026. Follow-up to the [output sufficiency matrix](session-event-sufficiency.md).
Compared main `a0f5c8d` with `terra/native-tool-cuts` at `b2d527a`.
The SQLite open fix on main has a patch-equivalent change on the branch.

**Keep ordinary resume on the compatibility journal for Claude and Codex.**
Direct delivery of selected live patches is useful independently. Reading
the pilot capture as history would require an installed base and a
verified publication position. The isolated experiment now checks both
for a restricted stream from creation. The pilot has neither guarantee.

## Where the paths split

- Main already has host ingress, a pull API, SQLite checkpoint and patch
  transactions, plus the compatibility journal. The journal's v2 encoding
  still calls `For(row).Convert(row)` in
  [Writer.Encode](../src/Gorynych.Service/JournalUpdateFormat.cs). A native
  upsert cannot safely take this snapshot conversion a second time.
- The branch carries original live agent messages, thoughts, tools and terminals alongside the
  compatibility notification, with a separate root state path.
  [SessionFeed](../src/Gorynych.Service/SessionFeed.cs) applies client
  capabilities, routing and ordering. The private envelope does not enter
  the journal. Ordinary resume cannot promise the same bytes and boundaries.
- The branch adds writer fencing, base installation and a consistent
  [ReadView](../src/Gorynych.Service/SqliteNativeIngressStore.Base.cs).
  The [capture loop](../src/Gorynych.Service/AgentHost.NativeWriter.cs)
  has no installer. A successful resume may produce an explicitly incomplete
  diagnostic segment. Neither that segment, a preview nor the root replay
  marker proves the child histories and live boundary.
- The [isolated writer](session-runtime.md#publication-on-a-created-root)
  invokes [TryReplayNativeAsync](../src/Gorynych.Service/SessionFeed.NativeReplay.cs)
  using the position published under the feed gate. Synthetic tests also
  supply a cursor directly. Preflight rejection permits fallback.
  Failure after output begins detaches the observer to avoid splicing histories.

## Pilot inventory

On Phoenix-PC the running service binary reported `e45aa55`. Local settings
enabled native capture, upstream v2 for both adapters and journal shadow.
This differs from both reviewed revisions. R-PC-167 was not inspected.

[InventoryNativeReplayInputsBeforeAnySyntheticInstall](../tests/Gorynych.Tests/SqliteNativeBaseTests.cs)
reads a SQLite backup before any test installation. Set
`GORYNYCH_NATIVE_CUT_PROBE` to a capture database, run that test with
`--report-trx` and inspect its standard output. Counts cover distinct
(adapter, root) pairs across routes, checkpoints, bases and diagnostic
segments, including inactive routes. The last column overlaps the others.

| Adapter | Roots | No checkpoint | Checkpoint only, no base | Installed base | With diagnostic rows |
|---|---:|---:|---:|---:|---:|
| Claude | 4 | 4 | 0 | 0 | 4 |
| Codex | 20 | 19 | 1 | 0 | 8 |

One Codex window had 12 patches. Replaying those into a fresh synthetic
producer can construct a cut. That experiment cannot certify the original
source. The [separate diagnostic probe](../tests/Gorynych.Tests/NativeHostCutTests.cs)
saw 123,305 rows across 13 segments, 122 terminal listings and 121 matched
exits. Segment endpoints can omit exits. These counts establish neither a
lost terminal nor correct rendering in a client.

## Matrix delta and remaining output obligations

The [combined trace](session-runtime.md#combined-trace-and-cutover-decision)
and [cold cache test](../tests/Gorynych.Tests/ClientV2FaceTests.ColdCache.cs)
use scripted producers. The table distinguishes those results from live
capture. AHP columns in the original matrix remain output requirements.

| Fact | Evidence today | Required before relying on native history |
|---|---|---|
| Route, order, replay | Route token fences stale writers even on the same connection. Root filtering allows empty advances. | Bind each publication to its original connection, owner and position. Reset on replacement. Keep hostSeq, journal positions, native cursors and AHP sequences separate. |
| Execution and accepted input | Runtime can observe foreground intervals and bindings. Cold replay can lose the Steer label and service ID. | Preserve acceptance, ordered input IDs and blocks, actual dispatch, owning execution and terminal cause separately. Unknown stays unknown. |
| Steer and peer mail | Claude's negotiated experiment correlates individual processed results. Codex echoes can identify an input. Neither generic handoff nor idle proves consumption. | Retain claims, retry receipts, mail and report settlement outside history. Never send on replay. AHP 1.0's single slot cannot represent 1.1's ordered steering and queued items. Preserve disposition per ID. |
| Messages, reasoning, tools | [Host cuts](../src/Gorynych.Service/NativeIngress.Cut.cs) accept text replacements, chunks and a subset of tool blocks. | Compare ordered blocks, absent vs null, corrections and long tails. Refuse unsupported content before output. |
| Terminal and background | Live v2 preserves binary chunks and the current inventory, including idle foreground. | Verify announcement, exit, transfer and removal per route across reconnect. Missing inventory is unknown. Historical idle cannot settle current work. |
| Native and service children | Simple announcements are supported. SpawnOrigin can retain the original generation across continuation. | Verify parent route, assignment, native tool and child in both directions for AHP. Never infer an execution or a tool from text. Test late children and reused IDs. |
| Approval and forms | Current host owns actionability. | Handoff with pending approval, denial and cancellation must give one terminal outcome and no repeated decision. |
| Plans, compaction, diffs, media, extensions | Individual patches can pass a client projection even when the cut reducer refuses them. | Require a valid base after compaction, explicit media availability and safe handling of unknown updates. Keep fallback for unsupported roots. |
| Session metadata, usage, notices | Live root state can preserve partial metadata. Native history excludes live synchronization. | Reconcile current config, provider per chat and clears separately. Never manufacture usage or restore stale actions from history. |

**Separate hosted input blocker.** The storage team's scripted reuse test
(`3915234`) exposed old pending text when a new session reused an ID. Real
Claude ID reuse remains unverified. In [Conductor](../src/Gorynych.Service/Conductor.cs)
native deletion can succeed before BeginDrain commits. Reject conflicting
creation before catalog replacement. Persist deletion intent before external
I/O and block ambiguous pending access until reconciled. Preserve receipts
and avoid automatic deletion retries. Keep hosted steering opt-in.

## Independent comparison results

[Storage fault injection](native-ingress-storage.md#independent-completeness-check-for-native-replay)
detected all nine deliberate faults on both scripted adapter paths using
the producer schedule. At `6466dd3` the reader rejected only the interior
ordinal gap. Both replay markers could arrive with an incomplete history.
The integrated [verified reader](native-ingress-storage.md#eligibility-for-experimental-native-replay)
now requires host evidence for the base and every advance, including
empty ranges. The tests reject all nine faults and four additional range
mutations before any history reaches the observer. Unverified captures
remain diagnostic only. This check starts when the host samples its window.

[NativePublicationLagsDurableCaptureUntilTheHostForwardsThePatch](../tests/Gorynych.Tests/ClientV2FaceTests.NativePublication.cs)
checks the other direction. It runs the scripted producer separately under
each adapter name through a hosted connection, an actual bound writer, a
reopened SQLite reader and two ACP v2 clients. All expected frames are fixed
before RPC. One live client witnesses the ordered entity stream. The other
is the isolated replay target. Four idle frames force eviction in the small
test window. The host can still supply an exact initial base with the tool
and the latest idle state. The test verifies both base rows independently
and checks subsequent ranges with NativeRangeOracle. At each replay it
checks ReadVerifiedView separately from the publication witness.

| Checkpoint | Observed publication | Replay result |
|---:|---:|---|
| 5 | 7 | Refused while the two identical chunks are ahead of storage |
| 8 | 7 | Refused while the completed patch is held after ingress and before host forwarding |
| 8 | 8 | Both chunks in order, explicit null preserved, replay marker received |
| 11 | 11 | Corrected text matches the live and experimental replay streams |

At `6466dd3` the last case had an unknown publication position. The
compatibility projection suppressed a whole replacement after a chunk
with the same message ID. The live client saw the old text and the next
tool, while the reopened native view retained the correction. The
[direct message path](session-runtime.md#live-upstream-messages-and-reasoning)
now delivers the original replacement. The test requires an exact match
on the live wire, in the reopened view and on experimental replay.
No prompt or insert was sent.

The client witness independently checks wire output at controlled stops.
Runtime now makes the decision from the source predecessor chain and local
route identity. The private observer injects a stall only. The comparison
also checks the following cases.

- A verified empty advance from 11 to 13 allows publication at 11.
  The next root event at 14 follows 11 directly. A mixed pull ending at 16
  with the last root event at 15 refuses replay.
- A missing publication followed by a later tool breaks the chain. A
  service-only input also prevents replay. Expanding one native snapshot
  to two compatibility chunks preserves eligibility.
- A re-open on the same RPC invalidates the old route. Replacing the
  SQLite attachment alone invalidates the old writer at snapshot time.

## Next comparison, in order

1. **Runtime** extends the fixed producer schedule to a bounded independent trace at the producer boundary
   before ingress and compatibility conversion. Include connection and root,
   ordered source positions, explicit empty ranges, counts and a final
   boundary. Track prompt and insert calls separately. Keep content local
   to isolated fixtures. Extend the restricted publisher to cover actual
   prompts, service-owned input and child routes with independent evidence.
2. **Storage** measures the cost of verification and checks continuity
   through eviction, rollback, trim, capacity and a replaced link or GUID.
   Measure both idle polling and sustained chunk delivery.
3. **Joint** start with one newly created text root per adapter in isolation.
   Compare an independently reduced trace with live, resume, reconnect and
   cold reconstruction, including retained and missing journal controls.
   Require zero new dispatches and agreement with Coordination. Extend to
   the original matrix fixtures before widening coverage. Record a refusal
   as a coverage gap, never as a successful comparison.
4. Only then select eligible v2 reads before the first frame. Keep the v1
   projection at the edge and the journal for mixed and unsupported history.
   Retire the lossy shadow observer once the independent trace covers its
   cases. Bound diagnostic archives separately. Dual journal equality is a
   compatibility regression check only. Removing duplicate persistence
   requires proof of retained service-only facts and a tested rollback reader.
