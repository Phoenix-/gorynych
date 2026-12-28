# Reading retained ACP v2 history directly (#207)

## Reference behavior

Use a conversation opened for the first time as the reference for a full read.
The user may have started it in the harness, continued it on another client or
last opened it with a much older conductor. In all three cases an ACP v2 reader
asking from the beginning should see the ordered history the adapter can
return now, with its message IDs and its current state. The same rule applies
after loss of the local cache.

A local checkpoint can establish that yesterday's journal survived a restart.
It cannot establish that the harness still has precisely that history. An
unchanged file can be missing new work or contain a message the harness no
longer returns. A cache optimization would have to preserve the same result
as opening without a checkpoint. Changing Gorynych's architecture must never
require rewriting a harness archive.

Keep application-owned facts separate. A missing overlay is normal for an
imported conversation. Existing key receipts still belong to the component
that accepted those keys. A read preserves them, does not recreate a public
ID from text or order and never resubmits a prompt or Steer. A message
missing in replay establishes only that the adapter did not return it on
that read. In particular it says nothing about whether work was executed.

## Isolated reader

[Conductor.NativeHistory.cs](../src/Gorynych.Service/Conductor.NativeHistory.cs)
provides a one-shot diagnostic for a single explicitly selected root. The
[subscription and input experiment](native-session-integration.md) extends
this path with separate, explicit test options. There is no
command-line switch, new storage schema or change to the default reader.
The service still uses its catalog for discovery and coordination. It leaves
the journal, receipts and any pre-existing checkpoint in place. It issues
no client position and makes no checkpoint.

1. The client requests [ACP v2 session resume](https://agentclientprotocol.com/protocol/v2/session-setup)
   with `replayFrom: { "type": "start" }`. Lookup may discover an external
   session through `session/list`. Reject earlier local marks. Serialize
   explicit opens of the same root and check for outstanding work.
2. On the private host link, request a fresh native `session/resume` from
   the beginning. The bridge records the in-memory position of this opening
   before accepting its frames. Its existing private `gorynych/nativeRead`
   metadata is stripped before forwarding to the adapter and the client.
   A staged `_session/read` cannot substitute for this opening.
3. Require the history marker on the ordered RPC reader before accepting
   the resume result. Read the bounded host window after the recorded
   position. Reject gaps, resets, missing markers, an unsupported route or
   an unsuccessful RPC before sending any history. A close invalidates the
   read even if the session returns on exactly the same connection.
4. Send the validated frames in adapter order, followed by the resume
   result. Preserve [ACP v2 message updates](https://agentclientprotocol.com/protocol/v2/prompt-lifecycle)
   by entity kind and ID. Omitted content preserves the entity, an array
   replaces it and explicit null clears it. Append chunks only after
   initialization of that specific entity. A thought and an answer may use
   the same ID. Do not copy a compatibility projection back into the journal.
5. The reader does not subscribe or become a writer. Release the opening
   and turn locks before client I/O. Check the route before each output
   frame and again at the end. A failure during output can leave a partial
   stream. A reader needs the successful RPC result as well as the marker.

Only idle root text, including thoughts, is covered. The adapter must supply
a current idle state without background work after the marker. Live text,
child routes, tools, unknown state and unsupported blocks cause refusal.
The reader omits fork cursors and pre-marker usage samples, which can arrive
late from an earlier opening. Usage may also arrive after the one-shot read.
The window has a fixed budget. A large history can exceed it. This experiment
cannot establish that every previously seen or acknowledged event survived
in the harness. It does not hand a snapshot over to a live subscriber.

## Checks

[The fixture](../tests/Gorynych.Tests/ClientV2FaceTests.NativeHistory.cs)
runs the actual Conductor and in-process AdapterHost with scripted ACP v2
peers. Compare complete client updates to the adapter frames, independently
of journal positions, lengths and digests.

- Across both adapter names, both journal encodings and loaded or unloaded
  sessions, 136 cases start with a host receipt and no checkpoint. Two
  identical prompts have different IDs. Keep a second session alive, evict
  the first session's buffered frames and restart the conductor. Exercise
  intact, rolled-back, missing, suffix-only and edited journals. Each reader
  starts afresh. Check earlier v1 marks, including one after the second
  answer, in both client orders. Verify byte-for-byte preservation of the
  old files and key receipt, unchanged host receipt and no new input.
- Another 24 cases start with a matching checkpoint for four messages. A
  fresh replay returns six messages, two messages or an explicit failure.
  Even on failure the reader cannot substitute the old four messages.
- An external session starts with no catalog entry and either an absent
  JSONL or a corrupt copy locked against access. Its history grows between
  readers. [Route tests](../tests/Gorynych.Tests/ClientV2FaceTests.NativeHistoryRace.cs)
  pause the reply in transit, admit a second reader, close the route,
  reuse the same RPC or disconnect the host. During output, revocation
  after the first frame or immediately after the marker stops further
  frames and fails the request. A second reader can complete while the
  first reader's output is blocked. A host without native read support
  fails before requesting a resume.
- With `GORYNYCH_TEST_NATIVE_HISTORY` set to a path-separated list of local
  crash fixture directories, the offline test replays the recorded native
  resume after the separate staged read. It checks both clients against
  that resume with the old JSONL locked.

Run the suite from the repository root with
`dotnet test --project tests/Gorynych.Tests -c Release --filter "FullyQualifiedName~ClientV2FaceTests.NativeHistory"`.
The archive and live controls skip when their fixtures are absent.

### Observations on isolated sessions

The offline run used 18 recordings (6 Codex, 12 Claude). Each of the two
readers received 244 frames across the recordings, including 77 user and
assistant message headers.

An independent comparison assembled the text on each side by kind and ID,
applying replacements and appends in wire order. The old client and native
resume agreed on all message IDs, roles, order and text in 14 of 18 sessions.
Across the 18 sessions they shared 74 messages (75 old, 77 native).
Filtering to those shared IDs preserved the same order and text in every
session. The remaining four differences were all on Claude.

| Previous client messages | Native messages | Codex sessions | Claude sessions |
| ---: | ---: | ---: | ---: |
| 1 | 1 | 0 | 3 |
| 4 | 4 | 0 | 4 |
| 5 | 4 | 0 | 1 |
| 5 | 5 | 6 | 0 |
| 5 | 6 | 0 | 3 |
| 6 | 6 | 0 | 1 |

In three recordings Claude returned an additional synthetic assistant
message after continuation. In one recording an acknowledged user ID was
in the earlier client's history but absent from the native read. Preserve
each adapter's actual replay. Neither difference licenses transcript repair
by guessing or a retry.

[The live control](../tests/Gorynych.Tests/ClientV2FaceTests.NativeHistoryLive.cs)
reopened two isolated sessions per adapter, including both directions of the
Claude discrepancy. Each session was read by two clients on a cold host with
a locked journal copy and by two more on a separate cold host without a
journal. All 16 reads matched the adapter's ordered transcript and retained
user IDs. No prompt or Steer was sent. The tested adapters were
`codex-acp` 2.17.0-gorynych.1 and `claude-agent-acp` 0.119.2-gorynych.2.

For this control, use only a previously created, idle crash fixture with
its original test workspace and retained session. Set `GORYNYCH_LIVE=1`,
point `GORYNYCH_CODEX_DIALOGUE_ENTRY` and `GORYNYCH_CLAUDE_PROCESSING_ENTRY`
at the adapter entry modules and set `GORYNYCH_TEST_CODEX_HISTORY` and
`GORYNYCH_TEST_CLAUDE_HISTORY` to their corresponding fixture directories.
Filter to `NativeHistoryLiveReadOnly`. It checks the original workspace,
observes the upstream calls and compares the raw native feed with both
clients. Never substitute a working session for a test fixture.
