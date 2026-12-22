# Delegation and assignment lifecycle

A spawned child has a retained assignment with an ID, generation, status and summary.
A parent continues already user-authorized work by sending `send_message` to its immediate
child. The stored parent relationship determines the trusted delegation envelope. Other
messages are peer discussion and grant no user authority. An old child without a retained
spawn assignment receives a parent envelope without an assignment link. A direct user turn
in a child is linked to its open spawn assignment when a report is captured.

`list_assignments`, `read_assignment` and `update_assignment` are available to participants.
The managed tools accept the child's `session_id` or an `assignment_id` (`assignmentId` is
an alias). `status` aliases `outcome`. Generation, revision and operation ID are optional;
pass an operation ID and the original revision for an explicit retry. A child can record
completed, blocked, failed or open; a parent can record completed or cancelled. A turn
ending or a report arriving is not an assignment outcome. Published matching reports are
shown by `latestReportId`; reports remain independently retrievable. A terminal spawn
assignment is reopened with a new generation for the next parent message.

The coordinator inbox and blocked notifications remain for existing delegation records.
Session activity remains separate from assignment status. Background work observation does
not itself prove completion. The legacy `_gorynych/delegate_task` method has been removed.

A child's terminal assignment update outside a service-started turn records a pending
parent notice with the assignment transition. The service reconciles it at startup and
when pumping the parent's mailbox. The notice identifies the child, assignment generation,
outcome and summary; its stable identity makes admission retryable. If a native turn is
being captured, reconciliation waits for it: a report carrying the outcome or an accepted
message to the parent replaces the notice. If a notice was already queued, a later native
report carrying the same outcome is retained without a second wake. A service-started turn
continues to use its existing report and coordinator paths. Delivery of the notice automatically restores an archived parent. For a full-access parent, the notice gives the outcome and asks it
to read the summary with `read_assignment`, as for other coordinator notices.

## The parent's authority

The child cannot see what the user agreed with its parent, so the service tells it how to
weigh the parent's words (issue #112). The spawn task carries the header
`[Task from parent session_id <parent> · assignment_id <id>]`, and the text after it says that
the task is the parent's wording, not the user's own. The same paragraph follows the spawn task
and every parent message:

> The parent acts for the user within what the user agreed with it in its own session, which
> you cannot see. Its messages may refine, replace or extend your task; follow them as you
> follow the first one. What the user says in this session directly takes precedence.

Without it, literal models (Codex Terra in three cases) read the spawn prompt as the user's own
instruction and refused the parent's later stages or design changes as widening the user's
scope. Only the stored immediate parent gets this wording; peers and other machines still
grant no authority. Modes and approvals are enforced by the harness, so the text does not
mention them.

Both texts also say when to record an outcome: once, `completed` when the whole task is done,
`blocked` when the child cannot continue without someone else, `failed` only when the task
cannot be done. Finishing a stage or ending a turn is not an outcome. An earlier footer, "Before
ending, use update_assignment …", made children close the assignment, often as `failed`, at the
end of every turn.

## Tried and removed

Usage from 16–29 November 2026 covered about 3,300 messages, 1,900 turn results and 31
delegations. The following managed tools were removed because their usage did not justify
their complexity:

- Completion reminders, notices, group observation, autopilot and recovery: zero calls;
  `--completion-auto` was never enabled.
- Continuations and background-task listing: three calls, all failed, and zero continuations.
- Reply waits and reminders: nine calls against roughly 1,400 replies.
- Explicit `delegate_task`: 31 calls against 2,257 `send_message` calls. A message to an
  immediate child now continues its assignment.

On 13 December 2026 the completion owner, group observation, automatic pilot, completion
claims and their private host bridge were removed. Report-note and peer-turn delivery retain their independent
handoff protections. Old `completion-host-ledger.json` and `completion-auto-pilot-*` files are
left on disk unused, as is `reply-reminders.json`. Old mailbox completion claims, receipts,
streams and reply waits are ignored; messages and assignments remain available. Continuation
and reply-wait APIs and internals were removed; older report identities remain readable. Legacy
synchronous messaging and its internal recovery, and background-task registration and listing,
were removed. Session activity remains available.
The retired settings keys ignored on load are `peerTurnReplies`, `completionAuto`,
`completionProject`, `completionGroup`, `completionInstance`, `completionObserveProject`,
`completionObserveGroup` and `completionObserveInstance`. See [messaging](messaging.md)
and [report storage](report-storage.md) for delivery details.

## Peer-turn results

Parent-to-child managed messages are classified as spawn delegations and currently do not enter peer-turn settlement. An explicit reply is delivered, but peer-turn suppression is not evaluated for that delegation; child-report delivery remains separate.

Peer-turn replies are on by default; `--no-peer-turn-replies` disables them. This enables new sender-addressed captures for ordinary direct `send_message` turns on negotiated hosted headless Claude, Codex and omp 19.7.0+ routes, including outside senders. The service must have supplied the managed `gorynych` MCP server for the exact live session and connection. A client-supplied `gorynych`, `--no-peers`, an unknown server form, an unsupported adapter or host, and a session without a proven live binding use the existing delivery path. The binding is not reconstructed from a surviving host and is cleared on load or resume; those sessions remain on the existing path until a fresh proven binding is available. A client-supplied stdio `gorynych` is not replaced to establish this feature.

The source message ID, mailbox admission sequence, sender, recipient and prompt ID bind a capture to its triggering turn. On a successful terminal, the final answer goes to that sender regardless of its relationship to the recipient. An automatic answer does not itself start another automatic-answer chain. An empty successful turn creates no empty message. Long results use the bounded report preview, indicate truncation and give a `read_report` reference.

An explicit `reply_message` suppresses the automatic answer only when native evidence identifies that exact call in the originating turn and the mailbox confirms the accepted reply ID, participants, triggering message and later sequence under the settlement lock. Acceptance and delivery are separate: a later delivery failure follows the ordinary failure-notice path. A reply to another message or an ordinary `send_message` does not suppress this turn's answer. A versioned proof from the managed tool's validation of empty reply text, before request creation or dispatch, leaves the automatic answer eligible when the matching native call carries that exact proof. Generic tool errors, lost or malformed proof, timeout and transport failure do not establish refusal.

Outside senders can use `read_report` with their mailbox identity to read their own retained peer capture. Kimi and DSH ACP updates have not been shown to carry a complete, correlated accepted MCP receipt for this purpose; Claude TUI hook updates likewise have not established the complete turn-bound proof. These routes stay on the old path until that evidence is established.

The full captured report remains subject to bounded retention. The exact sender and recipient can read its peer capture; parent history remains governed independently by the existing parent and `report:false` policy. A distinct parent is not woken merely because a turn initiated by another peer ended. If a parent message was journaled as steered into that turn, however, the turn is shared: the peer result is settled as usual and the parent receives a separate ordinary child report bound to the current assignment generation. Completed, failed and blocked assignments include their current outcome, summary and revision in that report, even when the child recorded the outcome before the turn ended. The parent report identifies that the steer's receipt is unconfirmed: journaling alone does not prove that the agent received it. This errs on the side of notifying the parent even when the steer is uncertain. If report storage cannot fit the additional report, the peer result still settles and the parent report is dropped with a service warning; the retained peer capture remains available under its existing access rules. An explicit message to that parent retains its own ordinary delivery semantics. A peer result does not change an assignment outcome.

The host durably publishes terminal evidence with the capture. A confirmed terminal with absent or incomplete peer evidence, an unconfirmable witnessed reply, or an incomplete capture settles as `outcome_unknown`, without an automatic peer message. A distinct parent is not woken unless its message was journaled into the shared turn, in which case the separate parent report is still created subject to the rules above. A host-reported capture failure and recovery after proven exit of the exact original producer also retain an unknown disposition; available report content and known terminal facts remain separate. A live or unverifiable producer and a missing receipt remain unresolved; retryable mailbox pressure defers settlement without authorizing another handoff. Failed, cancelled and stopped terminal facts are retained separately from successful-answer suppression.

Settlement and any outbound message share a mailbox COW commit. The exact source and report remain pinned until the report is durably retained and the matching mailbox/report acknowledgement completes. Recovery uses the saved identity and mailbox incarnation, including after restart without the launch option; an interrupted or uncertain native handoff is not replayed. Disabling the option stops new peer admissions and does not discard in-flight recovery.

Windows tests exercise the ordinary service executable, its separate AdapterHost, FakeClaude and the managed MCP server, including an accepted explicit reply, an automatic result, fallback and uncertain recovery. An isolated Windows smoke with Claude Code 2.1.302 also confirmed that an accepted reply suppresses the automatic result and that the versioned pre-accept refusal is preserved in native output and yields one automatic result.
## Reports for self-started turns

The [continuation proposal](continuation-semantics.md) evaluates when a
specific result can wake its recipient. The rules below describe current delivery.

The conductor captures self-started turns from Claude headless's `gorynych/agentTurn`
markers and Claude ACP v1's AIR `autonomous-turn` tasks. It binds an open parent
assignment and includes a terminal outcome, summary and revision observed during the
turn. A native report identifies the turn as self-started. Successful empty turns with
no outcome do not produce a report; failures and recorded assignment outcomes do, even
without final text. Captures contain bounded observed text and say when it may be
incomplete. Published conductor-owned captures are acknowledged on recovery.

An accepted `send_message` or `reply_message` to the parent suppresses the report only
when the tool evidence and mailbox receipt identify that message in the native turn.
Unknown evidence does not suppress it. Successful intermediate turns without an
assignment outcome are retained without waking the parent when there is positively
observed background work or queued child work. Failed turns and reports carrying
an explicit completed, blocked or failed outcome remain eligible for delivery
even when work remains. The ordinary deduplication rules still apply.
The AIR task representing the autonomous turn itself is not background work. Clearing
background work does not later deliver an intermediate report.

A terminal `update_assignment` outside a service-started turn has a durable fallback
notice, keyed by assignment, generation and revision. It is reconciled on startup and
mailbox pumping and is suppressed when the matching acknowledged native report carries
the outcome for delivery. A legacy stored-only report cannot settle a pending
notice, even after its producer is acknowledged. Recovery does not reopen notices
already settled by a previous version. A report that arrives after its matching notice was queued is retained
without another wake. See [report storage](report-storage.md) and [messaging](messaging.md).

Codex, Kimi, DSH and omp do not have this native report capture; their terminal
assignment updates use the fallback. The host's independent orphan capture remains
limited to interrupted Claude turns: a normal native turn ending while the conductor is
absent has no native report, although a later assignment update can trigger the fallback.
Coverage of Monitor and scheduled wakeups in each background observation is not proven.
ACP v1 uses its [extension points](https://agentclientprotocol.com/protocol/v1/extensibility);
[ACP v2 preview](https://agentclientprotocol.com/protocol/v2/prompt-lifecycle) defines
foreground state and background snapshots. An empty observed subset does not establish a
complete empty inventory. The versioned evidence and limitations are in
[harness-support](harness-support.md), [session activity](session-activity.md),
[adapters](adapters.md), and `harness-probes/`. Live Monitor, background command and
ScheduleWakeup probes remain to be run separately.
