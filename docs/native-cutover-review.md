# Native replay cutover review (#207, 26 December 2026)

Keep the journal as the ordinary reader. Continue the isolated ACP v2
observer experiment. The tests below cover a single root. The live tool
and replacement runs used different sessions. No AHP client was exercised.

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

## Decision by path

| Path | Decision and evidence still needed |
| --- | --- |
| Continuous root, known creation | Candidate for a test-only reader. Require verified coverage, matching input revision and receipts, current owner and a publication boundary checked under the feed gate. |
| Replacement, isolated output | Keep per-subscriber evidence. Exercise a tool and Steer across the same replacement and prove service input gaps cannot be silently skipped. A local input flag is scoped to one feed lifetime. |
| Replacement, ordinary subscribers | Blocked. Resume import breaks publication tracking. Prove the transition to live fanout for this subscriber, including events during the write. A completed isolated output cannot authorize other clients. |
| Missing inputs, trimmed ranges, stale route or unsupported projections | Refuse before the first frame and allow the ordinary journal path. After a partial output discard that connection. A second history on the same connection can duplicate events. |
| Children, background work, pending approvals and delivery | Keep scripted coverage separate from live claims. Verify routing, terminal lifetimes and current actionability on each producer before extending eligibility. Preserve coordination records and receipts independently. |

Repeat with a fresh adapter process per root using the opt-in variables
in [session runtime](session-runtime.md#automatic-checkpoints-in-the-isolated-writer).
The unprivileged scripted cases run in NativeDialogueReplaysPublishedInputsOnce
without provider access. Keep the existing journal format and retention
policy until ordinary recovery, publication and fallback are proven together.
