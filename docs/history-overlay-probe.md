# Partial history overlay probe, 2026-12-26

This is an offline feasibility check for [history overlays](history-overlay.md).
No change to the reader, writer or recovery path. Do not remove the journal.

## Space on two machines

On each machine copy primary journals to an empty scratch directory per
adapter. Match sessions by catalog agent, omit other agents, preserve the
presence of each adjacent .trimmed file. Reject copies whose size, mtime,
file identity or trim status changes during copying. This gives per-file
observations, not a simultaneous database snapshot. No copies were rejected
for these groups. Run `python tools/Gorynych.JournalProbe/history_overlay.py
inventory DIRECTORY` once per directory. The output observations.db must
not already exist.

| Machine | Adapter | Journals | Trimmed | JSONL bytes | SQLite bytes |
|---|---|---:|---:|---:|---:|
| Phoenix-PC | Claude | 66 | 3 | 62,984,906 | 2,494,464 |
| Phoenix-PC | Codex | 190 | 145 | 1,342,438,169 | 7,847,936 |
| R-PC-167 | Claude | 50 | 30 | 267,504,715 | 5,132,288 |
| R-PC-167 | Codex | 29 | 21 | 190,841,095 | 2,289,664 |

The four fresh databases use 17,764,352 bytes, 0.95% of 1,863,768,885
bytes. This includes pages and indexes, excludes WAL and obligations.
The inventory retains local sequence, message IDs, selected input metadata,
changes in tool status, explicit child IDs and turn boundaries including
legacy agentTurn. It omits transcript bodies and tool payloads. Of the Claude
observations 2,338 lack a direct anchor. Keep them unbound. A non-null key
alone does not demonstrate a match either.

This candidate set includes some reproducible IDs and misses facts absent
from the surviving journals, including some identity mappings. It is
neither a lower nor an upper bound on lifetime storage. 199 of 335 files
are trimmed. Measure incremental growth before setting any safety limit.
No conclusion about replay latency follows from the size ratio.

## Native sources and historical reads

On Phoenix-PC use one long inactive transcript per adapter. Copy the native
file and compare with root updates from a fresh ACP v2 process using
`_session/read` from start and the corresponding trimmed service journal.
Both reads reached replay_complete. No prompts or Steers were sent.
This avoids opening a writer on an existing conversation. These are
historical reads, not live session/resume or a shared atomic cut.

* Codex 2.17.0-gorynych.1, session 01a1e601…, 142,497,043 native
  bytes and 17,002 root updates.
* Claude 0.119.2-gorynych.2, session ded3d923…, 23,666,987 native
  bytes and 7,649 root updates.

Run the same script with `compare NATIVE_JSONL UPDATES_JSONL JOURNAL_JSONL`.
The five output columns count distinct non-null candidate IDs in each role.
The middle file contains bare updates for one root. Intersections compare
exact strings only. They do not prove content parity or assignment.

| Entity | Native | Read | Journal | Native ∩ read | Read ∩ journal |
|---|---:|---:|---:|---:|---:|
| Codex user | 562 | 562 | 64 | 562 | 64 |
| Codex agent | 1,298 | 1,189 | 196 | 1,189 | 188 |
| Codex tool | 4,764 | 4,764 | 901 | 4,764 | 833 |
| Claude user | 432 | 393 | 100 | 383 | 2 |
| Claude agent | 487 | 571 | 126 | 487 | 126 |
| Claude tool | 1,272 | 1,272 | 460 | 1,272 | 455 |

Codex uses completed items, client_id when present for user messages
and item.id for the selected tool kinds. A separate response-item
call_id comparison matched only 79 tool IDs. Claude candidates are
text-bearing user UUIDs, assistant message.id and tool_use IDs. Assistant
row UUIDs matched zero agent IDs. Counts vary with native event types,
synthetic inputs, compaction, filtering and the period retained. Especially
for Claude, do not infer missing prompts from unmatched service IDs.
Have each adapter identify its stable native keys. Retain proven aliases
when an ID was already exposed to a client. Never join by equal text.

## Assembly with missing evidence

Run `experiment DIRECTORY` on a quiescent copy of the
[three-turn Codex fixture](native-hybrid-pair.md). This separate live
experiment recorded a real resume. Read the initial dialogue and three
hybrid bindings from capture.db, then try the Handed receipt alone,
then no evidence. Keep the stream from restart-3-history.jsonl intact.
Annotate only unique user headers in scope. Compare the resulting service
IDs against journal-after-3.jsonl in order. Order checks the result and
does not select the binding.

All three views preserved ten messages. They recovered five, one and
zero of five service user IDs respectively. The full case uses diagnostic
data that a cold service cannot assume it still has. The receipt is
evidence of an alias in this fixture, not permission to retry. Unknown
or contradictory identities remain unbound. This checks identity only,
not restoration of tool chronology, pending work or turn ends.

Next compare isolated real resumes for both long transcripts against
these historical reads. Check repeated opens, changed IDs and service
inputs independently before choosing which aliases need durable storage.
