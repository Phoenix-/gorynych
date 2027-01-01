# Daily pilot TODO (#207)

Use two existing Codex sessions for the first trial. Each has its own input.
Start with fresh service storage and reuse each session's native history.
Keep the previous installation and its data available for rollback.

## Before switching the first machine

- [x] [Rehearse a switch and rollback](native-switch-rehearsal.md) on
  isolated copies. Close auto-reconnecting bridges before the service,
  restore the backup to a separate directory and check that both pilot
  turns are visible. Use separate pipes and data directories and allow
  only one active writer per native root.
- [x] [Recheck pending mail](native-switch-rehearsal.md#reviewing-a-stopped-copy),
  unfinished handoffs, report reservations and explicit user and parent
  stops at the switch. Keep held sessions out of automatic wake-up until
  explicitly released. Preserve external replies for collection. Keep
  ambiguous deliveries for review without resending them. A fresh
  database cannot establish that an input was never sent.
- [x] [Stream pilot history](native-streaming.md) beyond the former
  65,536-row and 64 MiB limits and discard delivered live messages.
  Check a second reader, cancellation, a missing child marker and two
  interleaved command histories on one host.
- [x] [Compare both working histories](native-streaming.md#read-only-comparison-with-codex)
  with the output of an isolated pilot host and two stdio clients.
  Measure ACP updates, bytes and time to first output using read-only
  native snapshots, including commands and a real subagent.
- [x] On the [scripted test setup](native-streaming.md#measurements-on-windows),
  check live input on both roots, reconnect to a busy tab after its prefix
  leaves the buffer and repeat across service restart and crash. Require a
  fresh open when idle before accepting input. Verify the accepted turn
  finishes once and the opening includes its reply.
- [x] [Share one service launch](native-steering.md#two-bridges-on-one-service)
  between concurrent pilot bridges. Confirm a single adapter host after
  reconnecting and check that shutdown leaves no waiting service able
  to take over. Cover a cold start, a crash and a planned restart.
- [x] [Recover a long busy Zed tab](native-streaming.md#losing-a-long-busy-tab-in-zed)
  after a scripted Steer and service restart. Check the visible loss of
  updates, a fresh replay through Reload Agent and the next input.
- [x] [Repeat the busy transition on isolated native writers](native-streaming.md#native-writer-recovery).
  Verify a real Steer on Codex and Claude, loss of the retained opening,
  the accepted answer, new input and full replay on a replacement host.
- [x] [Reopen after an idle unload](native-streaming.md#reopening-an-unloaded-tab)
  on the same real adapter process with both test sessions. Compare the
  full replay after explicit close and the default ten-minute idle timer.
- [x] [Keep an offline adapter stop](native-pilot.md#keeping-an-adapter-stopped)
  across restarts in a private pilot directory with both scripted adapters.
  Confirm that a global stop blocks a bridge launch and that releasing
  one adapter leaves the other stopped.
- [x] [Rehearse a return to the stored service](native-pilot.md#rehearsing-a-return-to-the-stored-service)
  with two scripted roots. Compare the stopped backup, late native turns
  and old prompt receipts after the restore. A journal-first marker alone
  does not establish that the restored reader has caught up.
- [x] On the scripted stand, [bind peer tools](native-peer-resume.md)
  to two existing writer roots on their current connections. Require
  fresh permission after service loss and check the linked reply.
- [x] [Exercise isolated native writers](native-peer-resume.md#native-runs-on-windows).
  Reopen both roots by machine, adapter and native session ID. Compare
  their history and replies through the editor bridge. Use one Codex
  host for two roots and separate services for the two mixed directions.
- [x] Verify [Steer on the editor bridge and between fresh peers](native-steering.md).
  Check both adapter directions, linked replies and waking an idle sender.
  Match live inputs to replay by root, ID and complete text. Exercise
  loss of a reader or service on either side of the adapter reply on
  the scripted stand. One correction must never count as two insertions.
- [x] In Zed, [queue a correction and click Steer](native-steering.md#manual-run-on-windows).
  Check the actual queue, one visible user message per input and the reply
  on the isolated scripted adapter.
- [x] [Observe two existing peers in Zed](native-peer-resume.md#two-existing-threads-in-zed)
  after authorizing their tools on the reopened connections. Verify
  both directions, the reply link and cold replay on a fresh host.
- [x] [Keep two existing pilot roots connected](native-pilot-pair.md)
  from a separate foreground process. Test two distinct workspaces,
  a second full history on each root, a manual enable, user cancellation,
  loss of an acknowledgment and explicit release on the scripted stand.
- [x] [Exercise the manual handoff](native-cutover.md) with the packaged
  controller, two independent workspaces, a failed editor launch and a
  guarded return on the scripted adapter.
- [x] Before assigning writers to the [two working Codex roots](native-cutover.md#first-working-pair), quiesce
  their original clients, verify the current backup and reconcile holds
  and messages. Confirm the right histories in Zed, explicitly authorize
  each peer and verify a linked exchange on their new connections.
  The two native test roots above have separate identities.
- [ ] Exercise harness start, cancel, stop, idle unload and restart during
  a working day. Preserve active turns, permission requests and background
  work through client reconnects. Verify that restarting the service does
  not release a stop or replay an old prompt.

## Moving to the everyday Zed profile

- [x] [Compare both provider catalogs](native-sessions.md) with the
  main profile on a detached copy. Keep the existing provider names,
  user drafts and overrides. Seed the reviewed archive and stop flags.
  Preserve local cards when a previously imported ID no longer appears.
- [x] [Rehearse the transition and return](native-daily-handoff.md)
  with the ordinary bridges, the old stop marker and a preserved late
  Steer. Check the original ledger after returning. Recover two busy
  peers and a linked answer after a cold launch on synthetic data.
- [x] [Exercise automatic delivery](native-automatic-coordination.md)
  during long replay, delayed insertion and user cancellation. Release
  inactive harnesses even when a stale tool process still exists.
- [x] Move both existing conversations to the everyday Zed profile.
  Verify ordinary input and a linked peer exchange. Check Model, Effort
  and permission changes after reloading onto the updated host.
- [ ] After normal logon with the pilot console closed, use the normal
  shortcut. Check the archive, local cards, a new tab in another workspace
  and linked Steer in both directions. Keep both backups through this check.
- [ ] Upgrade with a retry-capable bridge already running. Check automatic
  reconnection of a long busy tab without Reload Agent, duplicate input
  or cancellation. Record any manual recovery separately.
- [x] [Isolate editor commit](native-daily-handoff.md#editor-memory-during-daily-use)
  from adapter processes and compare retained ANSI buffers using both long topics.
- [ ] Measure editor private bytes and system commit separately from
  adapter and service memory during a working day with both long threads.

## Editor follow-up

- [ ] **Find unanswered questions.** Show an outstanding form count per
  interactive thread and provide next and previous navigation. Include
  the question text in thread search and scroll the live card into view.
  Preserve its original request identity. Recheck that replying or
  declining removes just that outstanding item, including after reconnect.
  An idle agent may still have unanswered forms that block a safe stop.

## Deferred work

- [ ] **Parent privileges.** Revisit how a direct parent's rights differ
  from a peer's for Steer, stopping a session, delegation and access to
  reports. Test revocation and missing parents. Keep the two pilot peers
  usable without granting parent rights based on a UI relationship.
- [ ] **One origin for interactive child sessions.** Follow the
  [AHP tool origin](https://microsoft.github.io/agent-host-protocol/reference/chat.html).
  Bind a new child to the immediate parent chat and the exact native
  `toolCallId` that created it. The parent's tool result must point back
  to that same child. Keep the original creation identity across restarts
  and later assignments. Reuse the [spawn evidence](session-runtime.md)
  when available. Preserve only the relationship if the harness cannot
  supply it on reopen. Do not retain a transcript to rebuild the tree.
- [ ] **Recover legacy creation calls.** First run a read-only survey.
  Group candidate child IDs from a backup of the legacy database by
  immediate parent. Scan each parent's native history once. Match a
  completed `spawn_session` call to its full result by native `toolCallId`
  within that parent. Require a unique match on the returned `session_id`
  and verify the original `assignment_id` and `generation` against creation
  records. Follow [RuntimeSpawnLinks](../src/Gorynych.Service/RuntimeSpawnLinks.cs)
  for evidence rules. Never substitute the latest assignment or generation.
  Report counts for verified, display-only, missing and ambiguous or
  conflicting cases before any import. A matching assignment without
  generation can support display only. In a separate, idempotent migration,
  persist only verified origins in the same form used for new children.
  Leave unresolved sessions independently usable. Do not copy transcripts,
  grant rights or reactivate old work.
- [ ] Project that same relationship into AHP and Zed. Derive
  [ACP v2 metadata](https://agentclientprotocol.com/protocol/v2/extensibility)
  for `session/list` and `session_info_update` after selecting the root.
  A legacy parent ID alone cannot identify a tool call. Leave old sessions
  independently usable without inventing calls or inferring new permissions.
  Test a hidden or archived parent, reused tool IDs in different parents,
  cold replay, live creation and independent input in both chats.
- [ ] Keep [ACP v2 subagents](https://agentclientprotocol.com/protocol/v2/subagents)
  exclusive to real harness subagents. Test a native subagent alongside
  two related interactive roots. Only the subagent uses `subagent_update`.
- [ ] **Assignment migration.** Reconcile both spawned and delegated tasks
  with their generations, outcomes, receipts and retained reports. Keep
  status separate from delivery. An `open` card can outlive an archived
  session. Require independent evidence before closing a card, resuming
  work or delivering an old message. Check archived and deleted sessions
  before importing links into the visible catalog.
