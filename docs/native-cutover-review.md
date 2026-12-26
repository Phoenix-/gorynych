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

## Combined Codex replacement on 1543b89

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
opening before Steer. Keep the original patch order. Evaluate any future
comparison of final tool state separately from proof of ordered replay.

Run `python tools/Gorynych.JournalProbe/check-native-follow.py DIRECTORY --tool-steer`
on a quiescent single-root fixture with capture.db, journal/, history,
resume, suffix, observer, source and live JSONL files. Omit the flag for
the text-only control (four history frames, one marker, six suffix frames).
The script reads raw SQLite and JSON without invoking the service reader.
It exits nonzero for both combined runs. A match checks these artifacts
only. It cannot certify upstream completeness or authorize a live switch.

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

## Decision by path

| Path | Decision and evidence still needed |
| --- | --- |
| Continuous root, known creation | Candidate for a test-only reader. Require verified coverage, matching input revision and receipts, current owner and a publication boundary checked under the feed gate. |
| Replacement, isolated output | Keep per-subscriber evidence. Reject reordered tool replay and prove service input gaps cannot be silently skipped. A local input flag is scoped to one feed lifetime. |
| Replacement, ordinary subscribers | Blocked. Resume import breaks publication tracking. Prove the transition to live fanout for this subscriber, including events during the write. A completed isolated output cannot authorize other clients. |
| Missing inputs, trimmed ranges, stale route or unsupported projections | Refuse before the first frame and allow the ordinary journal path. After a partial output discard that connection. A second history on the same connection can duplicate events. |
| Children, background work, pending approvals and delivery | Keep scripted coverage separate from live claims. Verify routing, terminal lifetimes and current actionability on each producer before extending eligibility. Preserve coordination records and receipts independently. |

Repeat with a fresh adapter process per root using the opt-in variables
in [session runtime](session-runtime.md#automatic-checkpoints-in-the-isolated-writer).
The unprivileged scripted cases run in NativeDialogueReplaysPublishedInputsOnce
without provider access. Keep the existing journal format and retention
policy until ordinary recovery, publication and fallback are proven together.
