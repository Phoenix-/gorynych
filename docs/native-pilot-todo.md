# Daily pilot TODO (#207)

Use two existing Codex sessions for the first trial. Each has its own input.
Start with fresh service storage and reuse each session's native history.
Keep the previous installation and its data available for rollback.

## Before switching the first machine

- [ ] Rehearse a switch and a rollback on isolated copies. Quiesce the
  old clients and auto-reconnecting bridges before stopping the service.
  Verify the backup can be restored. Give the pilot its own pipe and data
  directory. Allow only one writer per native session and account for work
  accepted during the pilot before switching back.
- [ ] Recheck pending mail, unfinished handoffs, report reservations and
  explicit user and parent stops at the switch. Keep held sessions out of
  automatic wake-up until explicitly released. Preserve external replies
  for collection. Keep ambiguous deliveries for review without resending
  them. A fresh database cannot establish that an input was never sent.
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
- [x] [Keep an offline adapter stop](native-pilot.md#keeping-an-adapter-stopped)
  across restarts in a private pilot directory with both scripted adapters.
- [x] [Rehearse a return to the stored service](native-pilot.md#rehearsing-a-return-to-the-stored-service)
  with two scripted roots. Compare the stopped backup, late native turns
  and old prompt receipts after the restore. A journal-first marker alone
  does not establish that the restored reader has caught up.
- [ ] Reopen the same two roots by machine, adapter and native session ID.
  Compare history and replies in Zed. Grant the two peers communication
  explicitly on their current connections. Exercise reconnection with
  [peer tools](native-peer-tools.md) on existing roots. The current test
  provisions tools at creation and reopens history without them.
- [x] Verify [Steer on the editor bridge and between fresh peers](native-steering.md).
  Check both adapter directions, linked replies and waking an idle sender.
  Match live inputs to replay by root, ID and complete text. Exercise
  loss of a reader or service on either side of the adapter reply on
  the scripted stand. One correction must never count as two insertions.
- [ ] In Zed, [queue a correction and click Steer](native-steering.md#editor-check).
  Check the actual queue, one visible user message per input and the reply.
  Repeat with the two existing pilot peers after their tools have been
  authorized on the reopened connections. The bridge and fresh pair
  checks above do not establish this.
- [ ] Exercise harness start, cancel, stop, idle unload and restart during
  a working day. Preserve active turns, permission requests and background
  work through client reconnects. Verify that restarting the service does
  not release a stop or replay an old prompt.

## Deferred work

- [ ] **Parent privileges.** Revisit how a direct parent's rights differ
  from a peer's for Steer, stopping a session, delegation and access to
  reports. Test revocation and missing parents. Keep the two pilot peers
  usable without granting parent rights based on a UI relationship.
- [ ] **Hierarchy in Zed.** Restore verified historical links between
  independent roots using the existing
  [`_meta["gorynych/parentSessionId"]`](service-protocol.md) on
  `session/list` and `session_info_update`. Apply this
  [ACP v2 metadata](https://agentclientprotocol.com/protocol/v2/extensibility)
  after root selection, only in the client projection. Keep the routing
  record independent. Check cold replay, live updates and a hidden or archived
  parent. Each visible root must still open and accept its own input
  according to its existing permissions.
- [ ] Keep [ACP v2 subagents](https://agentclientprotocol.com/protocol/v2/subagents)
  exclusive to real harness subagents. Test a native subagent alongside
  two related interactive roots. Only the subagent uses `subagent_update`.
  Preserve the [AHP projection](ahp-face.md) where a worker chat's
  [tool origin](https://microsoft.github.io/agent-host-protocol/reference/chat.html)
  names its parent chat and tool call, and the tool result links back.
- [ ] **Assignment migration.** Reconcile both spawned and delegated tasks
  with their generations, outcomes, receipts and retained reports. Keep
  status separate from delivery. An `open` card can outlive an archived
  session. Require independent evidence before closing a card, resuming
  work or delivering an old message. Check archived and deleted sessions
  before importing links into the visible catalog.
