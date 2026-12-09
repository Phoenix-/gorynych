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

1. Extend host and in-process native capture (`Hosts/AdapterHost.cs`,
   `Conductor.Reports.cs`, adapter activity projections and `SessionFeed.cs`). Bind a unique
   native turn and the exact parent, assignment ID and generation at start, excluding service
   prompts, history and subagent output. Reserve durably once per turn and stream final-candidate
   text through `ReportCapture`, resetting at tool boundaries. Seal terminal outcome and commit;
   preserve incomplete/unknown on loss, and retain existing interrupted recovery. Correlate a
   terminal assignment transition during this exact turn, including summary, without treating a
   previously closed or reopened generation as this turn's result.
2. Reuse P7's native tool evidence plus accepted mailbox receipt verification, extended to
   both message methods addressed to this parent. Serialize settlement with mailbox state and
   bind to this turn, identity and accepted message; distinguish confirmed absence from unknown,
   exclude subagents, and do not infer absence from an incomplete stream. Existing ordinary
   peer P7 is prompt-bound and only suppresses exact replies, so it cannot be reused unchanged.
   Unknown evidence must not assert dedup success or dispatch a possibly duplicate wake; retain
   an inspectable report and explicit uncertainty.
3. Decide wake at the ordered terminal boundary under the same coordination as mailbox admission:
   no queued child work, no foreground work and an authoritative complete empty background
   snapshot, including pending scheduled wakeups. A nonempty or unknown inventory is not idle.
   A failed native turn wakes regardless of background; preserve existing interruption semantics.
   Capture the decision durably with publication. Add a stored-only disposition to `ReportStore`
   and `Conductor.ReportDelivery.cs`; it must survive recovery and eviction bookkeeping and
   bypass both prompt and live-note paths, while remaining visible to `read_report`. It must not
   later wake merely because background work clears. Format native headers explicitly as
   self-started, not a reply to the parent. Keep assignment outcome in that same report.
4. In `Conductor.Assignments.cs` and mailbox/store transaction paths, enqueue an idempotent
   terminal-assignment notice carrying outcome and summary when a terminal child update is
   outside a service turn and the host cannot establish native boundaries or complete background
   evidence. Coordinate the transition, notice and any native report with generation and operation
   identity so races and restart cannot create two notices. Do not fabricate a native turn or
   final text. Define uncertainty explicitly for races with a live native capture.
5. In `Conductor.Mailbox.cs`, `PeersServer.cs`, and `docs/messaging.md`, return `started` only
   after actual immediate start; otherwise return `queue` with the actual reason
   (`reopensAssignment`, `notSupported`, `turnNotSteerable`, `hold`, or `busy`). Preserve ACP
   extension placement and document managed-tool receipt fields. Add focused fake-host, mailbox,
   store/restart and adapter tests for every branch, ordering race, dedup and no-wake behavior.

Before enabling really-idle decisions, isolated live probes should run Monitor, background
commands and ScheduleWakeup independently and together through each relevant host/version,
record ordered foreground/background snapshots, accepted message receipts and final text, then
verify clearing, failure and restart. These require real harnesses and possibly network; they were
not run in this read-only investigation. Unsupported or incomplete observations use the assignment
fallback; do not claim the specific wakeup gap is fixed until that coverage is established.
