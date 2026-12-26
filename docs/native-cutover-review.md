# Native replay cutover review (#207, 26 December 2026)

Keep the journal as the ordinary reader. Continue the isolated ACP v2
observer experiment. The tests below cover a single root. The initial runs used
separate sessions. The combined runs below test replacement during the
same conversation. No AHP client was exercised.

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

Both runs inserted Steer during a shell tool. The original source matched
the stored base and tail after the state collapse described above. Live
message chunks and tool patches matched saved history. On replacement,
all four messages retained their roles, mapped IDs and joined text. Both
observers produced zero frames and neither capture had a continuation.

| Stop point | Source / cut / tail | Original evidence | Replacement replay |
| --- | --- | --- | --- |
| Foreground idle | 27 / 23 / 4 | Terminal in background, tool in progress | Same tool failed after final message, exit -1 |
| Confirmed completion | 25 / 17 / 8 | Explicit exit 0 and completed tool | Same tool completed after final message, exit 0 |

In the second trace, zero-based source index 12 opened the tool before
Steer at 16. Idle at 20 still listed the terminal. Idle at 22 cleared
background before exit 0 at 23 and tool completion at 24. Wait for explicit
completion when testing a clean shutdown. The first run cannot establish
the cause of failure.

Resume combined seven initial assistant chunks into one and first showed
the tool after the final answer. Joining chunks cannot restore the missing
opening before Steer.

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

### Execution evidence

The combined probe reports a separate execution result for one Codex
shell call. Require an explicit tool-to-terminal content link on both
sides, consistent IDs, the same raw launch input, final tool status and
explicit terminal exit. Cross-check the original source against saved
history first. Missing or ambiguous evidence yields `unknown`. Compare
the last terminal command and cwd separately. This check covers neither
output fidelity nor current permissions to interact with the terminal.

The foreground-idle run yielded `unknown`. A later failure cannot supply
the absent original exit. In the clean run the execution result matched.
The last live terminal command was the short command, while resume showed
the full shell invocation. Both had the same raw launch input and cwd.
Keep the saved chronology and display fields intact. Neither result
authorizes handoff. Run `python tools/Gorynych.JournalProbe/test_native_follow.py`
for isolated checks without a capture or provider.

### Offline hybrid preview

Run `python tools/Gorynych.JournalProbe/check-native-follow.py DIRECTORY --hybrid-preview`
on the combined Codex copies. This opt-in simulation accepts the observed
single completed shell case only. Strict audit remains the default.

Keep the saved client chronology. In the clean trace the adapter reported
a terminal command change before the native Steer echo. The client saw
the accepted Steer before that change. Compare saved work patches with
the actual client stream. Skip only the ID-only header immediately before
a state listing that terminal in background. A capabilities-only patch can
also project to an ID-only update and must survive the comparison.
Compare native text chunks separately using the recorded input bindings.
Allow regrouping plain text within a message on resume. Require matching
execution evidence and use no resume frames in the output.

The clean copy yielded 20 saved frames, one replay marker and six successor
frames in memory. The earlier stop yielded no preview. The final suffix
is limited to session information and usage followed by idle with empty
background. Reject new work, unsupported entities or ambiguous execution.
The original observer emitted zero frames in both runs. These files do
not independently prove root ownership, successor range coverage, the
absence of service-only inputs or a publication frontier. A live test
must check those separately before sending anything. No cursor is saved.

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

## Two new turns and a second replacement

NativeHybridSecondRestartLive extends NativeHybridConcurrentLive on a
disposable Codex root. Use GORYNYCH_LIVE=1 and GORYNYCH_CODEX_DIALOGUE_ENTRY.
The first host runs the command and accepts Steer. On the second host,
one complete text turn overlaps the diagnostic history delivery. The
newly attached client sends the next prompt. The third host opens the
same root through ordinary ACP v2 resume from start, with no new prompt.

Only the test writer opts into CaptureHybrid. The joining subscriber
retains its first verified turn with the actual sampled end cursor. After
admission it records a bounded second set of successful live writes and
the host's explicit service/native ID binding on that connection. A
missing or second binding, changed receipt, detached client, unsupported
batch or changed prefix prevents capture. Both turns must pass Covers.
Cursor ends come from the host, including any advances for other roots.
The capture never infers an ID from identical input text.

See [two-turn storage and offline verification](native-hybrid-pair.md).
Both turns commit together. Until the second turn is verified there is
no new durable hybrid prefix. The ordinary checkpoint, input digest and
continuation remain untouched.

The independent comparisons use two different representations. The
ordinary client must retain the original service IDs, ordered message
chunks and text. MatchesRestart compares the new native history with
the old tool result, both original messages and bindings, then checks
the next four messages in order by native ID and concatenated text.
Codex can combine chunks and move the tool start on native replay.
The stricter chronological reader remains disabled. No recovery from
a missing predecessor or switch away from the service journal is implied.

An isolated codex-acp 2.17.0-gorynych.1 run with low effort yielded
20 history frames, one marker and six suffix frames. Actual successor
positions advanced from 20 to 31 to 42. A fresh third host returned 19
native history updates. The ordinary client saw four user messages,
including the original Steer. The stopped fixture includes
journal-before-restart.jsonl, restart-history.jsonl, restart-suffix.jsonl
and restart-client.jsonl in addition to the concurrent delivery files.
A second run advanced from 20 to 33 to 46. The offline probe verified
all eight ordered messages on both copies. The original checkpoint
remained at 25 on its original connection in both cases.

## Concurrent delivery on the active diagnostic subscriber

NativeHybridConcurrentLive uses the same opt-in environment as
NativeHybridNextTurnLive. Both use a preopened Codex root and a fresh
diagnostic ACP v2 connection. The test pauses that connection after its
first history frame. An ordinary client asks for the random word from
Steer and receives the entire answer before the pause ends. After resume
returns the newly attached client asks a different question for the same
word. Early prompts on the joining connection are refused.

The feed registers a bounded replay tail between two matching host and
SQLite reads. Any activity during that validation invalidates the opening.
Once delivery begins the feed orders concurrent rows. The client receives
the saved history, one marker, the verified idle suffix and the buffered
rows. Before admission the writer checks the original replay and suffix
again. A service-only row can arrive without a native advance. For a
concurrent native turn the diagnostic requires a single source-bound
service/native ID pair and compares the delivered text, agent chunks,
session metadata, usage events and state transitions with the host.
The native stream must start with running. The subscriber must see the
service running frame, the service input and then the native running frame.
All three running frames require empty background and no error or stop
reason. Both streams must end in idle with end_turn and empty background.
No other state frame is accepted within the sampled text turn.
Native quota and usage fields can differ from client state metadata.
Completion can precede the original final answer only when both histories
agree. The original tool start still comes from saved history.

At an empty tail the feed samples journal position before reserving SQLite.
A short BEGIN IMMEDIATE excludes route changes and checks attachment,
connection, predecessor checkpoint and digest. The local writer lock
serializes admission with revocation. A nonblocking feed gate attempt and
a final retirement check protect the transition to ordinary fanout. New
rows or contention require another pass after releasing the reservation.
No host RPC, journal read or wire write takes place inside the reservation.
Overflow, changed receipts or commands, unsupported work, missing evidence
and stale ownership fail the experiment. Discard a failed connection even
if it has already received frames.

On codex-acp 2.17.0-gorynych.1 with low effort, one run captured 25 source
updates (cut 16 plus 9), then 20 history frames, one marker and six suffix
frames. Both clients saw the same 15 updates for the concurrent turn.
The joined client received another 15 updates for its own question. Both
answers matched the word. Each native turn contained 14 updates. Run
`python tools/Gorynych.JournalProbe/check-native-follow.py DIRECTORY --joined-race`
on a stopped fixture to compare both turns and journal boundaries.

This is a bounded test for one completed concurrent text turn. There is
no claim of coverage for partially published turns, multiple prompts,
recovery after another restart, children or new background work. Ordinary
resume continues to use the journal.

## Earlier same-connection handoff on a quiet root

At 51e4d70 NativeHybridNextTurnLive kept the regular opener to warm the
replacement host. A fresh diagnostic ACP v2 client then sends session/resume
from start and session/prompt on one RPC connection. Only an internal test
overload supplies the writer. There is no client capability or service flag.
The separate disposable observer remains read-only.

Under the feed gate the diagnostic client reserves a bounded replay tail
before reading the hybrid sample. During output it has no session hold.
After output the writer rereads the host and SQLite evidence. The final gate
checks the local route, activity, receipt and input latch, and rejects even
one buffered update or a command change. Success attaches the client and
removes its tail under that same gate. A failed opening must be discarded,
including any partial output. Never retry by appending journal history.
The tests pause after frame one and check early prompt refusal, receipt
changes, route loss, ingress growth, service input and ordinary fanout.

On codex-acp 2.17.0-gorynych.1 with low effort the original 31 updates
split into 19 at the cut and 12 in the tail. Strict resume still refused.
The new subscriber received 26 history frames, one marker and six successor
frames matching the isolated observer byte for byte in the saved JSONL.
The next question and correct random word appeared once each on the same
connection (11 upstream updates and 12 client updates). The old checkpoint
and input revision stayed intact. The offline --next-turn check compares
joined.jsonl when present, preserving support for earlier captures.

This proves a quiet transition on a preopened root only. No durable new
input binding across a second restart was tested. External SQLite changes
after the last read require local invalidation. Overlapping publication
still needs a proven boundary for draining, and a feed-local input latch
cannot cover previous feed lifetimes. Ordinary resume stays on the journal.

## Earlier next turn after isolated preview

[NativeHybridNextTurnLive](../tests/Gorynych.Tests/ClientV2FaceTests.NativeHybridNextTurn.cs)
uses GORYNYCH_LIVE=1 and GORYNYCH_CODEX_DIALOGUE_ENTRY. It starts a fresh
Codex root with a timed command, puts a random word in the insert-only
Steer and waits for settlement before terminating the host. A regular
ACP v2 client resumes from start. Journal-first replay can finish before
native open. Wait for the open gate and verify the retained native replay
before testing either observer.

On codex-acp 2.17.0-gorynych.1 with low effort, the strict observer
refused before output. A fresh attachment on the same replacement host
delivered 26 original frames, one replay marker and six idle suffix frames
on the disposable observer. The ordinary client asked for the word without
providing it. It did not occur in the prior assistant answer. The new
turn returned the exact word in six chunks. The pre-ingress trace had 12
updates and the ordinary client saw 13, including an extra state update.
One user input appeared on each side. Their IDs differed. The client
receipt agrees with the client input and journal. The test does not
establish a durable binding to the new native user ID.

An additional preview after this turn failed before output. The original
checkpoint and input digest were unchanged, with no saved continuation.
The ordinary client was separately attached throughout. This experiment
cannot authorize live fanout to the disposable observer.

Run `python tools/Gorynych.JournalProbe/check-native-follow.py DIRECTORY --next-turn`
on the stopped fixture for independent comparison of the wire, next turn
and unchanged journal prefix. Use `--hybrid-wire` for preview alone.
[NativeHybridStorageTests](../tests/Gorynych.Tests/NativeHybridStorageTests.cs)
takes a path-separated GORYNYCH_HYBRID_COPIES list of stopped directories.
It checks each historical frame after reopening, rejects the stale token
after same-connection rebinding, and corrupts only a disposable backup to
check refusal with an intact native graph and a changed Steer binding.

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
