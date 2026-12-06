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
not itself prove completion. The historical `_gorynych/delegate_task` method still accepts
calls from older clients, but the managed tool is no longer advertised.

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

This is an interface reduction, not yet full removal of the old implementations. Completion,
continuation, reply-wait and guarded-handoff internals and legacy ACP methods remain. Guarded
handoff is shared with report delivery; its removal is pending a separate decision after the
parallel report-delivery change and review. Existing data is still loaded. The background-task
registration method and listing have been removed, while session activity remains available.
See [messaging](messaging.md) and [report storage](report-storage.md) for delivery details.

## Peer-turn results

Parent-to-child managed messages are classified as spawn delegations and currently do not enter peer-turn settlement. An explicit reply is delivered, but peer-turn suppression is not evaluated for that delegation; child-report delivery remains separate.

Peer-turn replies are on by default; `--no-peer-turn-replies` disables them and the legacy `--peer-turn-replies` remains accepted. This enables new sender-addressed captures for ordinary direct `send_message` turns on negotiated hosted headless Claude, Codex and Claude ACP routes, including outside senders. The service must have supplied the managed `gorynych` MCP server for the exact live session and connection. A client-supplied `gorynych`, `--no-peers`, an unknown server form, an unsupported adapter or host, and a session without a proven live binding use the existing delivery path. The binding is not reconstructed from a surviving host and is cleared on load or resume; those sessions remain on the existing path until a fresh proven binding is available. A client-supplied stdio `gorynych` is not replaced to establish this feature.

The source message ID, mailbox admission sequence, sender, recipient and prompt ID bind a capture to its triggering turn. On a successful terminal, the final answer goes to that sender regardless of its relationship to the recipient. An automatic answer does not itself start another automatic-answer chain. An empty successful turn creates no empty message. Long results use the bounded report preview, indicate truncation and give a `read_report` reference.

An explicit `reply_message` suppresses the automatic answer only when native evidence identifies that exact call in the originating turn and the mailbox confirms the accepted reply ID, participants, triggering message and later sequence under the settlement lock. Acceptance and delivery are separate: a later delivery failure follows the ordinary failure-notice path. A reply to another message or an ordinary `send_message` does not suppress this turn's answer. A versioned proof from the managed tool's validation of empty reply text, before request creation or dispatch, leaves the automatic answer eligible when the matching native call carries that exact proof. Native Claude and Codex require that proof; Claude ACP's failed-update behavior and its duplicate risk are described below.

Outside senders can use `read_report` with their mailbox identity to read their own retained peer capture. Kimi and DSH ACP updates have not been shown to carry a complete, correlated accepted MCP receipt for this purpose; Claude TUI hook updates likewise have not established the complete turn-bound proof. These routes stay on the old path until that evidence is established.

The full captured report remains subject to bounded retention. The exact sender and recipient can read its peer capture; parent history remains governed independently by the existing parent and `report:false` policy. A distinct parent is not woken merely because a turn initiated by another peer ended. An explicit message to that parent retains its own ordinary delivery semantics. A peer result does not change an assignment outcome.

The host durably publishes terminal evidence with the capture. A confirmed terminal with absent or incomplete peer evidence, an unconfirmable witnessed reply, or an incomplete capture settles as `outcome_unknown`, without an automatic message or parent wake. A host-reported capture failure and recovery after proven exit of the exact original producer also retain an unknown disposition; available report content and known terminal facts remain separate. A live or unverifiable producer and a missing receipt remain unresolved; retryable mailbox pressure defers settlement without authorizing another handoff. Failed, cancelled and stopped terminal facts are retained separately from successful-answer suppression.

For Claude ACP the producing host binds its ordered ACP observations to a host-generated turn ID (stored as version 2 `hostTurnId`, not a native UUID) and its host stream. Only the matching managed session's prompt and receipt participate. A failed ACP tool update permits the automatic result; if acceptance was actually lost in a transport error, this can duplicate a reply. See the [adapter evidence boundary](adapters.md#claude-acp-preview).

Settlement and any outbound message share a mailbox COW commit. The exact source and report remain pinned until the report is durably retained and the matching mailbox/report acknowledgement completes. Recovery uses the saved identity and mailbox incarnation, including after restart without the launch option; an interrupted or uncertain native handoff is not replayed. Disabling the option stops new peer admissions and does not discard in-flight recovery.

Windows tests exercise the ordinary service executable, its separate AdapterHost, FakeClaude and the managed MCP server, including an accepted explicit reply, an automatic result, fallback and uncertain recovery. An isolated Windows smoke with Claude Code 2.1.302 also confirmed that an accepted reply suppresses the automatic result and that the versioned pre-accept refusal is preserved in native output and yields one automatic result.
