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

A child's terminal assignment update outside a service-started turn records a pending
parent notice with the assignment transition. The service reconciles it at startup and
when pumping the parent's mailbox. The notice identifies the child, assignment generation,
outcome and summary; its stable identity makes admission retryable. If a native turn is
being captured, reconciliation waits for it: a report carrying the outcome or an accepted
message to the parent replaces the notice. If a notice was already queued, a later native
report carrying the same outcome is retained without a second wake. A service-started turn
continues to use its existing report and coordinator paths. An archived parent retains the
notice until restored. For a full-access parent, the notice gives the outcome and asks it
to read the summary with `read_assignment`, as for other coordinator notices.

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

Peer-turn replies are on by default; `--no-peer-turn-replies` disables them and the legacy `--peer-turn-replies` remains accepted. This enables new sender-addressed captures for ordinary direct `send_message` turns on negotiated hosted headless Claude and Codex routes, including outside senders. The service must have supplied the managed `gorynych` MCP server for the exact live session and connection. A client-supplied `gorynych`, `--no-peers`, an unknown server form, an unsupported adapter or host, and a session without a proven live binding use the existing delivery path. The binding is not reconstructed from a surviving host and is cleared on load or resume; those sessions remain on the existing path until a fresh proven binding is available. A client-supplied stdio `gorynych` is not replaced to establish this feature.

The source message ID, mailbox admission sequence, sender, recipient and prompt ID bind a capture to its triggering turn. On a successful terminal, the final answer goes to that sender regardless of its relationship to the recipient. An automatic answer does not itself start another automatic-answer chain. An empty successful turn creates no empty message. Long results use the bounded report preview, indicate truncation and give a `read_report` reference.

An explicit `reply_message` suppresses the automatic answer only when native evidence identifies that exact call in the originating turn and the mailbox confirms the accepted reply ID, participants, triggering message and later sequence under the settlement lock. Acceptance and delivery are separate: a later delivery failure follows the ordinary failure-notice path. A reply to another message or an ordinary `send_message` does not suppress this turn's answer. A versioned proof from the managed tool's validation of empty reply text, before request creation or dispatch, leaves the automatic answer eligible when the matching native call carries that exact proof. Generic tool errors, lost or malformed proof, timeout and transport failure do not establish refusal.

Outside senders can use `read_report` with their mailbox identity to read their own retained peer capture. Kimi and DSH ACP updates have not been shown to carry a complete, correlated accepted MCP receipt for this purpose; Claude TUI hook updates likewise have not established the complete turn-bound proof. These routes stay on the old path until that evidence is established.

The full captured report remains subject to bounded retention. The exact sender and recipient can read its peer capture; parent history remains governed independently by the existing parent and `report:false` policy. A distinct parent is not woken merely because a turn initiated by another peer ended. An explicit message to that parent retains its own ordinary delivery semantics. A peer result does not change an assignment outcome.

The host durably publishes terminal evidence with the capture. A confirmed terminal with absent or incomplete peer evidence, an unconfirmable witnessed reply, or an incomplete capture settles as `outcome_unknown`, without an automatic message or parent wake. A host-reported capture failure and recovery after proven exit of the exact original producer also retain an unknown disposition; available report content and known terminal facts remain separate. A live or unverifiable producer and a missing receipt remain unresolved; retryable mailbox pressure defers settlement without authorizing another handoff. Failed, cancelled and stopped terminal facts are retained separately from successful-answer suppression.

Settlement and any outbound message share a mailbox COW commit. The exact source and report remain pinned until the report is durably retained and the matching mailbox/report acknowledgement completes. Recovery uses the saved identity and mailbox incarnation, including after restart without the launch option; an interrupted or uncertain native handoff is not replayed. Disabling the option stops new peer admissions and does not discard in-flight recovery.

Windows tests exercise the ordinary service executable, its separate AdapterHost, FakeClaude and the managed MCP server, including an accepted explicit reply, an automatic result, fallback and uncertain recovery. An isolated Windows smoke with Claude Code 2.1.302 also confirmed that an accepted reply suppresses the automatic result and that the versioned pre-accept refusal is preserved in native output and yields one automatic result.
## Planned: reports for self-started turns

This section is a design proposal, not implemented behavior. ACP v1 is the current
standard; [ACP v2 preview](https://agentclientprotocol.com/protocol/v2/prompt-lifecycle)
models autonomous foreground activity and complete background snapshots. Use v1's
[extension points](https://agentclientprotocol.com/protocol/v1/extensibility) for
Gorynych metadata. Do not equate an empty observed subset with a complete snapshot.

| Host | Self-started boundary | Background evidence | Parent-message evidence |
| --- | --- | --- | --- |
| Claude headless | `HeadlessSession` marks `gorynych/agentTurn` start/end; `AdapterHost.CaptureNativeUpdate` and `Conductor.AgentTurn` consume it. Currently only interrupted native reports are published. | `background_tasks_changed` becomes a complete native task snapshot (`adapters.md`); coverage of Monitor and scheduled wakeups specifically needs a probe. | Service-prompt P7 is supported; native-turn correlation and complete proof for both managed message tools still need implementation and verification. |
| Codex | Native `turn/started` and `thread/status/changed` mark activity (`session-activity.md`); native report capture is not wired. | Terminal registry polling gives `backgroundKnown`, a subset; empty is not proof of no other work. | P7 exists for controlled turns; native turn attribution and `send_message` suppression are not established. |
| upstream claude-acp | ACP v2 can express autonomous running/idle; the current prompt-bound P7 path does not establish a native report boundary. V1 autonomous boundaries are unproven. | V2 background snapshot; v1 AIR is only a subset (`UpstreamAirTasks`). Coverage of scheduled wakeups is unproven. | V2 P7 is prompt-bound; v1 has deferred hooks and no complete barrier. Neither proves native-turn message dedup today. |
| upstream codex-acp | V2 state updates can express autonomous foreground activity; current report capture is prompt-bound, native boundary unproven. | V2 snapshot; v1 AIR observes terminal subset. Coverage beyond observed work needs proof. | P7 off even on v2: upstream notification errors can be swallowed (`adapters.md`). |
| Kimi | No self-started turns observed; ACP prompt boundaries only. | F10 says no own turns; no complete background inventory established. | P7 not built; MCP visibility blocked on checked 2.8.1. |
| DSH | Autonomous turn boundaries not established; idle since last update is a fallback. | No reliable complete inventory (F10). | Tool updates contain evidence, but P7 is not built and subagent attribution remains unresolved. |
| omp | Autonomous background boundaries not established; 19.4.9 smoke kept async bash and follow-up inside prompt. | That smoke is not a complete background inventory or scheduled-wakeup proof. | P7 off: no ordered complete terminal barrier. |

Evidence: `adapter-contract.md` section 7, `session-activity.md`, `harness-support.md`
F10/P7 and upstream preview tables, `adapters.md`, and the versioned smoke artifacts in
`harness-probes/`. These do not prove all autonomous cases. In particular, foreground idle
alone and `backgroundKnown: []` do not establish really idle.

Implementation outline:

1. Start with Claude headless and upstream claude-acp, using available native turn
   markers, including v1 activity markers where present. Extend the existing
   `EndLocalNativeReport` and `Hosts/AdapterHost.cs` interrupted-report path for normal
   and failed turns; do not introduce a parallel pipeline. Bind the eligible parent and
   assignment generation and capture the final text and any terminal assignment outcome.
   Codex follows if inexpensive; Kimi, DSH and omp use the assignment fallback only.
2. Suppress only on positive, turn-bound evidence of an accepted `send_message` or
   `reply_message` to the parent. Reuse existing P7 evidence where applicable; unknown
   evidence means deliver the report, accepting a possible duplicate. Exclude subagent
   calls and messages addressed elsewhere.
3. Wake unless live background work is positively observed, such as a nonempty snapshot,
   AIR or terminal subset, or a visible pending scheduled wakeup. Unknown or partial
   evidence counts as idle. A failed native turn always wakes. For positively observed
   work, commit the report with a durable stored-only disposition, readable via
   `read_report` and bypassing both live note and prompt delivery. Do not wake later
   merely because background work clears. Keep existing recovery semantics; add only
   the persistence needed for stored-only delivery. The header identifies a self-started
   turn and the same report carries any assignment outcome and summary.
4. In a later stage, add an idempotent terminal `update_assignment` fallback when no
   service-started turn or adequate host boundary/background observation exists. Carry
   the outcome and summary, avoid a second notice for a matching native report, and
   retain assignment generation identity. Also fix `send_message` receipts in
   `Conductor.Mailbox.cs` and `docs/messaging.md`: return the accepted delivery choice
   and a reason for a known downgrade. A later refusal is observed by the mailbox,
   after the acceptance receipt. Preserve ACP extension placement and cover the
   decisions with focused tests.

Isolated live probes should exercise Monitor, background commands and ScheduleWakeup
through each relevant host/version, recording ordered foreground/background snapshots,
accepted receipts and final text, including failure and restart. These require real
harnesses and possibly network; they were not run in this investigation. Missing
observation must not silently prevent the parent from hearing the result.
