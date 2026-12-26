# Native replay cutover review (#207, 26 December 2026)

Keep the journal as the ordinary reader. Continue the isolated ACP v2
observer experiment. The original tool and replacement runs used different roots.
A separate combined run exercised both on one root. No AHP client was exercised.

## Evidence

- On d544f50 with the additional [cold-copy assertions](../tests/Gorynych.Tests/ClientV2FaceTests.NativeDialogueLive.cs),
  a real codex-acp 2.17.0-gorynych.1 session ran a timed shell tool, accepted
  an insert-only Steer, and returned to idle. The adapter default model with
  low effort ran after the provider rejected the requested mini model.
  The two journal input IDs and Steer flag matched the saved inputs.
  Message text per role and first appearances of tool IDs agreed between
  journal and wire. Cold dialogue replay matched the wire message sequence,
  tool and terminal patches and final background inventory.
- The adapter callback independently records the ordered upstream updates
  before compatibility conversion. For a fresh stream with only this root,
  each position accounts for one update. The test compares those updates
  with a SQLite backup, collapsing only the initial cut's state snapshots.
  It checks route, history bit, foreground interval and JSON for every
  retained patch. Both views share the adapter intake. An event omitted
  before that point remains outside this check.
- Deleting the input snapshot on a second disposable backup leaves a
  verified native graph and the original checkpoint. Dialogue reconstruction
  refuses the copy. The surviving cursor cannot authorize history delivery.
- A separate live Codex replacement experiment used an isolated observer.
  A read-only check of the raw journal, SQLite, saved history, native resume,
  suffix and observer output found matching message blocks after mapping
  the service user ID through the recorded native binding and allowing a
  null header metadata field. The first run refused before output. After
  the Runtime change the output contained exactly four history frames,
  one replay marker and six live updates including metadata, usage and idle.
  SQLite retained the previous connection at position 8. The successor
  marker at 6 and end at 12 belong to a different connection. These numbers
  cannot be compared across hosts.
- Claude Haiku stopped before the tool with an upstream authentication
  error (-32000). Scripted Claude and Codex both passed the copy checks
  with and without a native echo. Live Claude remains unverified.

## Tool, Steer and replacement on one Codex root

[NativeFollowToolSteerLive](../tests/Gorynych.Tests/ClientV2FaceTests.NativeFollowLive.cs)
runs the first host with one timed shell command. It submits one insert-only
Steer after an in-progress update and checks the response before the
terminal tool status. The test compares the native binding, journal and
cold copy, waits for the tool and background inventory to settle, closes
the first host, then resumes the same session through another host.

On codex-acp 2.17.0-gorynych.1 the first end_turn still listed the
terminal. Replacing the host immediately produced failed and exit -1 on
resume. This run alone cannot distinguish shutdown from a command failure.
With the original host kept alive, the background list cleared, the
terminal reported exit 0 and the tool completed. The resumed tool ID,
terminal ID, exit code, message identities and concatenated text matched
after mapping the service inputs to their native IDs. The order differed.
The original tool started **before** Steer. Replay first introduced it
**after** the final reply and omitted the in-progress transition. Streaming
text chunks were also combined.

The combined test independently checks that ordering difference. When
observed, it requires refusal before any frame, no observer position, no
saved continuation and unchanged prior inputs and checkpoint. A pass in
that case means the guard worked. It does not establish a successful
handoff. The scripted tool-reordered case changes only relative order.
A future reader needs evidence for the original order or must keep the
journal fallback. Do not equate terminal completion with message ordering.

### Where Codex loses the live order

The following read-only checks used codex-cli 0.180.0 and the installed
codex-acp 2.17.0-gorynych.1 bundle. All three stopped fixtures were
single-turn, single-root paginated threads. Two hosts were stopped after
settlement and one while the command was still listed. No new turn was
requested. These are measurements of those fixtures, not a general
ordering guarantee.

| First host at shutdown | Command start before Steer | Command end after final message | Stored outcome |
| --- | ---: | ---: | --- |
| Settled | 776 ms | 1,532 ms | completed, exit 0 |
| Settled | 767 ms | 2,048 ms | completed, exit 0 |
| Still listed | 739 ms | 416 ms | failed, exit -1 |

1. The original host saw the command in progress before the Steer. In
   each Codex rollout, the first record with that exact execution ID
   was the completed CommandExecution item at zero-based ordinal 27,
   after Steer (21), the final agent message (22) and task completion
   (26). The earlier custom tool wrapper used a different ID. Its text
   is not a join key for the execution.
2. In a read-only query of thread_history_1.sqlite, thread_items ordered
   by rollout_ordinal gave 13, 14, 21, 22, 27. The command occupied one
   row at 27. Its started_at_ms preceded Steer. Its completed_at_ms
   followed the final message. The table is an implementation detail,
   unsuitable as a Runtime dependency.
3. On a separate app-server connection, read thread/read, then
   thread/items/list ascending with limit 100. Verify the last entry
   against a descending one-item read and require no next page for this
   fixture. Compare with thread/turns/list ascending with itemsView=full.
   Both returned the same five items in SQLite order. This checked
   stopped threads without repeating thread/resume. Compare the user
   clientId with the stored NativeId, and agent and command IDs with the
   corresponding ACP IDs. All five matched the recorded ACP resume in
   order, including command status and terminal exit via the tool's
   terminal reference. In the interrupted run the original host only
   witnessed in_progress. The later failed result was already in Codex.
4. The pinned [history reader](https://github.com/Phoenix-/codex-acp/blob/8128d321da63420705901fe37df0643ffb626252/src/CodexAppServerClient.ts#L792-L827)
   walks ascending pages up to a captured last item. Both item and entry
   carried matching start and completion times here. The
   [entry timestamps](https://github.com/Phoenix-/codex-acp/blob/8128d321da63420705901fe37df0643ffb626252/src/app-server/v2/ThreadItemEntry.ts)
   are nullable. The [replay loop](https://github.com/Phoenix-/codex-acp/blob/8128d321da63420705901fe37df0643ffb626252/src/CodexAcpServer.ts#L5192-L5240)
   emits updates for one item together. [CommandReporter.history](https://github.com/Phoenix-/codex-acp/blob/8128d321da63420705901fe37df0643ffb626252/src/tool-calls/reporters/CommandReporter.ts#L156-L186)
   takes the start report's status from that stored item. A completed
   item therefore does not replay the earlier in-progress transition.

The ordering difference is present before ACP conversion. Sorting whole
items by start time would move the result ahead of Steer as well.
Timestamps can corroborate an interval but cannot prove intermediate
terminal patches, output order or cursor boundaries. Keep the saved live
sequence for display and the strict refusal for native handoff. A future
comparison of final outcomes must be separate from replay authorization.

### Independent offline check

Run the [Python probe](../tools/Gorynych.JournalProbe/check-native-follow.py)
against a stopped single-root test directory with its original SQLite files.
Use the directory printed by NativeFollowLive for the control and the one
printed by NativeFollowToolSteerLive for the combined run.

```sh
python tools/Gorynych.JournalProbe/check-native-follow.py "<control-directory>"
python tools/Gorynych.JournalProbe/check-native-follow.py --tool-steer "<combined-directory>"
```

The probe reads capture.db in read-only mode and compares the journal,
bindings, resume, observer and stored continuation independently of the
C# reader. The combined mode also checks the adapter callback against the
base and tail, and compares client patches to saved history. It follows
the terminal reference in tool content. The probe expects exact replay
and exits nonzero for the reordered fixture even when the C# refusal test
passes. Joined text is diagnostic only. This check is specific to these
fixtures and does not certify arbitrary databases or authenticate data.

### Isolated hybrid output

[NativeHybridPreview](../src/Gorynych.Service/NativeHybridPreview.cs) accepts
one narrow Codex case on a dedicated ACP v2 observer. It compares four
text messages by role and ID using the two durable service-to-native
bindings. Only this comparison joins contiguous text chunks. It checks
one linked shell command and terminal, launch details, completed status,
exit 0 and an empty background list. A shorter display command in the
saved stream stays in place. The successor may supply session metadata
and usage followed by idle, with no pending work or child sessions.

[PreviewSettledAsync](../src/Gorynych.Service/SessionFeed.NativeObserver.cs)
writes the **saved publication order**, one replay marker and the new
idle suffix. In the first live run the source delivered a terminal
refresh before the Steer echo. The client already had the accepted
Steer before that refresh. Replaying raw source order would change
the conversation. The isolated observer received 20 saved frames, one
marker and six successor frames. The strict observer on a different
connection rejected the same reordered replay and received zero.

The observer reads the verified predecessor under the new attachment,
checks for service inputs and validates both windows again after writing.
A changed window can invalidate the result after frames have gone out.
Local revocation and newly observed native receipts stop the next frame.
Discard the output on failure. Even a successful preview seals the
connection for further publication. It grants no live subscription,
cursor, input permission or durable continuation. Ordinary replay still
requires exact overlap.

Run NativeFollowToolSteerLive with the Codex entry to compare
`hybrid.jsonl` with the original history, marker and projected suffix.
NativeHybridPreviewRequiresSettledWorkAndFreshRoute exercises a scripted
restart with distinct tool and terminal IDs, malformed evidence, a new
receipt, owner revocation and new work during output.

## Decision by path

| Path | Decision and evidence still needed |
| --- | --- |
| Continuous root, known creation | Candidate for a test-only reader. Require verified coverage, matching input revision and receipts, current owner and a publication boundary checked under the feed gate. |
| Replacement, isolated output | Keep per-subscriber evidence. The combined Codex run is ineligible due to reordered work. Prove service input gaps cannot be silently skipped. A local input flag is scoped to one feed lifetime. |
| Replacement, ordinary subscribers | Blocked. Resume import breaks publication tracking. Prove the transition to live fanout for this subscriber, including events during the write. A completed isolated output cannot authorize other clients. |
| Missing inputs, trimmed ranges, stale route or unsupported projections | Refuse before the first frame and allow the ordinary journal path. After a partial output discard that connection. A second history on the same connection can duplicate events. |
| Children, background work, pending approvals and delivery | Keep scripted coverage separate from live claims. Verify routing, terminal lifetimes and current actionability on each producer before extending eligibility. Preserve coordination records and receipts independently. |

Repeat with a fresh adapter process per root using the opt-in variables
in [session runtime](session-runtime.md#automatic-checkpoints-in-the-isolated-writer).
The unprivileged scripted cases run in NativeDialogueReplaysPublishedInputsOnce
without provider access. Keep the existing journal format and retention
policy until ordinary recovery, publication and fallback are proven together.
