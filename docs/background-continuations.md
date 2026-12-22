# When will an idle agent run again?

Engineering assessment, 22 December 2026. This is a diagnostic checklist and a
proposed interpretation for parent reports. It adds no wire fields or timers.
See the [continuation proposal](continuation-semantics.md) for the decision
rules, report wording and acceptance cases.
For the implemented contracts see [session activity](session-activity.md),
[adapter support](harness-support.md) and [delegation](delegation-and-task-lifecycle.md).

## What ends?

Consider a child that starts a build, reports progress and goes idle. The build
exits with an error. Who sees the exit, and who will act on it? A parent needs
both answers. Even a perfectly accurate count of running processes cannot give
the second answer.

| Boundary | What the observer learns | What remains open |
|---|---|---|
| [ACP v1 prompt turn](https://agentclientprotocol.com/protocol/prompt-turn) | A prompt returned a stop reason or failed. | Work outside the request, including later agent-initiated turns. AIR async tasks are an extension. |
| [ACP v2 foreground](https://agentclientprotocol.com/protocol/v2/prompt-lifecycle#foreground-and-background-work) | A foreground workflow can span several prompts and start without one. A transition to idle ends foreground activity. | The session may still own background work. A follow-up after idle starts foreground activity again. |
| ACP v2 background | A replaceable list of references to terminals, tool calls and subagents. A scheduled operation can be represented by a pending tool call. | Whether completion triggers a model turn, which previous turn it continues, and whether an external job is being observed. |
| [AHP chat](https://github.com/microsoft/agent-host-protocol/blob/spec/v1.1.0/docs/specification/chat-channel.md) | A chat has an active turn and terminal turn events. [Our face](ahp-face.md) projects the end of a prompt to a terminal event. | A terminal chat turn gives no inventory of future wakes. |
| [AHP 1.1 automation run](https://github.com/microsoft/agent-host-protocol/blob/spec/v1.1.0/docs/specification/automation-run-channel.md) | One execution of an automation can link several sessions and stay running while they await input. | This lifecycle belongs to an automation. It does not group arbitrary chat turns or discover native wake sources. |
| Gorynych assignment | An explicit outcome belongs to a generation of delegated work. A Report records a turn. | An open assignment alone neither keeps a process alive nor schedules another turn. |

Checked [ACP releases](https://github.com/agentclientprotocol/agent-client-protocol/releases)
(schema 1.39.0 and 2.0.0-beta.8) and [AHP releases](https://github.com/microsoft/agent-host-protocol/releases)
(spec 1.1.0). The [local ACP pins](acp-types.md) are 1.35.0 and 2.0.0-beta.5.
Gorynych speaks AHP 1.0.0. The comparison uses the current specifications,
without assuming the pinned implementations support newer features.

## Decision rules

Record foreground state, live resources, sources of the next turn and assignment
outcome independently. Scope every observation to the current session instance.
For each expected result identify the **owner**, **trigger**, **recipient** and
**dependency on the live process**. A timer for another task cannot take
responsibility for this build. A child waiting for its parent to answer cannot
also be the parent's only reason to expect progress.

| Evidence at the end of a turn | Resource decision | Information the parent needs |
|---|---|---|
| Foreground work or a request for input remains | Preserve the active workflow. | Who must act, if anyone. |
| A process-local timer or subscription is armed | Keep its owner loaded, even with no CPU activity. | What event can start the next turn and whose turn it is. A subscription may never fire. |
| A result is queued for an autonomous follow-up | Protect the handoff through consumption or cancellation. | Delivery is pending. Avoid a duplicate prompt. |
| A terminal is live, with no established wake path | Preserve the terminal. | The command runs, but nobody is known to be checking its result. Arrange observation if needed. |
| A service-owned message can wake a saved session | The message alone need not pin the native process. | Identify the expected delivery. A user or parent hold can defer it. |
| Complete evidence shows no pending wake or active work | Allow normal idle cleanup after grace. | The child needs new input if work remains. This says nothing about assignment success. |
| Evidence is missing, partial or stale | Preserve existing holds on unknown observations. Do not pin every unsupported agent forever. | Automatic continuation is unconfirmed. Keep the report actionable. |

An observed trigger is conditional. Cancellation, explicit Stop, process loss
and failed delivery can invalidate it. Report failures and requests for help
even when unrelated work is live. Do not infer pending work from prose, a
checklist, a successful tool invocation alone or replayed history.

ACP v2 asks the agent to publish `running` by the snapshot removing the last
item if it already knows about the follow-up. Otherwise the client should
allow a grace period starting at removal. A repeated idle snapshot is not a
second completion. An omitted or null list is unknown. An empty list clears
the reported inventory, but cannot prove coverage of omitted harness features.
If only pending or paused calls remain, nothing need be executing right now.

## Adapter matrix

Evidence labels refer to the specific layer described. **Live** cites earlier
[probe results](harness-support.md) or an observed incident. **Source** means
the code has a path for the event. **Open** requires a live trace. The native
adapters and the upstream ACP adapters are separate paths. A Gorynych child
session is also distinct from a harness's own subagent.

| Harness feature | Native event or continuation | What Gorynych can observe | Evidence and missing check |
|---|---|---|---|
| Claude background Bash / PowerShell | SDK task inventory and completion notification. The recipient may be a native subagent. | Headless consumes `background_tasks_changed`. Claude ACP v1 AIR exposes a subset. v2 can list a terminal. | **Live** v2 Bash survived foreground end and cleared on exit. **Open** test PowerShell and which agent actually resumes on success and failure. |
| Claude Monitor / Workflow | A Monitor can appear as `local_bash`. Match its task to the launching tool. An event can arrive while the subscription stays live. | Claude ACP v2 `src/v2/tasks.ts` at `25ef37c879e6` preserves the tool call for these tools. v1 AIR depends on SDK task evidence. | **Live** [hosted Monitor](#monitor-and-client-display) triggered follow-ups and reached the client. **Open** live GUI rendering and cancellation. Test Workflow separately. |
| Claude CronCreate / ScheduleWakeup / loop | [Stop hook](https://code.claude.com/docs/en/hooks) can expose `session_crons` separately from `background_tasks`. The session must be running to trigger the check on time. | Upstream Claude ACP 0.119.0 reported an empty v2 background list with a future recurring job registered. | **Live** [hosted one-shot](#execution-and-restoration) fired after idle timeout with the patched adapter. A closed session missed its deadline. **Open** early discovery after cold resume and repeated loop rearming. |
| Claude native subagent | [Native background subagents](https://code.claude.com/docs/en/sub-agents) can receive command completion themselves and later notify the lead. | v2 can refer to a subagent. A Stop hook on a subagent may describe the parent session's inventory. | **Source** check scope by ID. **Open** verify delivery to the child before counting the lead as resumed. |
| Claude autonomous turn | New foreground activity without a client prompt. | Headless agent-turn markers and Claude ACP v1 AIR autonomous tasks have [native report capture](delegation-and-task-lifecycle.md#reports-for-self-started-turns). | **Open** verify v2 reporting separately. A foreground transition alone need not produce a parent report. |
| Codex background terminal | app-server `thread/backgroundTerminals/list` reports live terminals. A late `item/completed` can still belong to the original turn. | Native Codex polls a partial registry. Codex ACP v1 uses AIR. v2 lists terminals and the service retains a hold even if client projection omits them. | **Live** no new owner turn observed on success, failure or cancellation. Check the result through an independent observer. |
| Codex native child | A wait can deliver a result inside the current turn. A late child notification can enter parent context without starting a turn. | v2 can list the child. Correlate the parent's `turn/started` and model request with the result. | **Live** [both experimental flags](#codex-delivery-and-activation) together produced new parent turns on both success and failure. Defaults did not. |
| Codex asynchronous SessionStart hook | Successful output can join a later model request. | No hook reference appeared in the observed v2 background list. | **Live** context arrived on the next eligible request. No independent wake observed. |
| OMP async jobs and yield | A waking job can extend the current run past native idle. A passive job can outlive it. | The ACP v1 bridge defers agent-initiated turns outside a live prompt. No job inventory appeared even with AIR requested. | **Live** [OMP probe](#omp-prompt-boundary) observed a second model call inside one prompt and a late result saved for later input. |
| OMP agents and messages | A queued IRC message can be held despite a positive wake receipt. Only the addressed agent woke on release. | No independent confirmation of delivery from the ACP inventory. | **Live** native recipient and hold tests. **Open** end-to-end routing through Gorynych. |
| OMP scheduler | An enabled native scheduler can fire with empty `wakeSources` and false `hasWakeAfterTurn()`. | The ordinary ACP host left a pre-registered entry overdue. Manually starting the scheduler invoked the model without forwarding its answer through ACP. | **Live** native and ACP probe. **Open** cold startup, detach and idle unload. |
| External build, detached process or remote collector, any harness | Work can outlive every native process. Only an explicit observer, callback or scheduled check links the result back to a session. | No general inventory. A tool returning a job ID establishes submission only. | **Open** verify the observer survives detach and reports a failing result. Without one, tell the parent the result still needs checking. |

OMP source reference at `e9f058d0dc`, under `packages/coding-agent/src`:
`session/agent-session.ts` (wakeSources, hasWakeAfterTurn, waitForRunEnd),
`task/executor.ts` (pending yields), `modes/acp/acp-agent.ts` (prompt settlement).
For Claude compare the [SDK inventory](https://code.claude.com/docs/en/agent-sdk/typescript#sdkbackgroundtaskschangedmessage)
with the Stop hook. An optional field in a type declaration is not a trace.

### Codex delivery and activation

The 22 December Windows probe recorded 38 traces with native app-server
0.179.0 and codex-acp 2.16.1 (bundled CLI 0.178.0), ACP v1 and v2. Real
processes used a scripted Responses API with a protocol observer attached.
Negative results refer to the observation window of roughly 4.4 seconds
after release. Idle unload, cold resume and Gorynych parent reports were
outside the probe.

| Native child result | What reached the parent |
|---|---|
| Explicit `wait_agent` | Success and error reached the model in the original turn. |
| Default settings, child finished after parent | A notification was recorded on the parent thread. The next explicit prompt exposed the result to the model. |
| Only `multi_agent_v2` or only `wake_on_agent_messages` | Neither single-flag control produced an autonomous parent turn. |
| Both flags enabled | Success and error each led to a new parent turn without client input on native, ACP v1 and ACP v2 paths. |

These are [Codex feature flags](https://github.com/openai/codex/blob/rust-v0.179.0/codex-rs/features/src/lib.rs).
Negotiating ACP v2 says nothing about the native multi-agent mode. Do not
change user settings or infer the active flags from a version string.
The result applies to a Codex-native child. A Gorynych child has its own
mailbox and separate report delivery.

In the native success trace the parent finished at 986 ms, the child at
1,138 ms and a new turn on the parent thread started at 1,177 ms. The
model request contained the child marker at 1,228 ms. The next client input
was at 5,459 ms. In the ACP v2 error trace the root reported idle with an
empty background list at 1,692 ms and running at 1,707 ms. Preserve cleanup
grace across that gap. With v1 AIR subagent support the client prompt could
stay open past native idle until the child finished.

For terminals, v1 AIR reported completion or failure. v2 reported exit
before removal. Cancellation could report unknown exit status before -1.
The PowerShell wrapper surfaced a test process's exit 7 as 1. Check the
terminal identity and outcome separately from a later foreground transition.

For an [async hook](https://learn.chatgpt.com/docs/hooks#how-background-hooks-run),
successful output reached the next request in an active turn or the next
explicit prompt while idle. The failing hook's stderr marker was absent.
Auxiliary requests for suggestions or titles do not prove result consumption.

### OMP late result turns

An ACP v1 host can represent an agent-initiated turn with the
[AIR async tasks convention](https://github.com/agentclientprotocol/claude-agent-acp/blob/v0.119.1/docs/air-extensions.md#autonomous-turn).
Gorynych advertises JetBrains Air v1 `asyncTasks` in the client capabilities.
The OMP fork confirms it in `initialize.result._meta.jetbrains.air` even
when autonomous calls are disabled. The operator controls those calls
with `acp.asyncJobTurns` (off by default). Gorynych enables it
in the per-launch `--config` overlay. Project settings and client metadata
alone cannot authorize extra model calls. Clients need no OMP-specific field.

Only live `taskType: "turn"` announcements with an `autonomous-turn-` ID
open a turn. A matching terminal state closes it. Stop uses `session/cancel`.
OMP reports owned running jobs and pending result deliveries as Air tasks.
Passive jobs also keep a detached session loaded. The session can unload
after the last observed task and any autonomous turn have ended. Task IDs
are opaque. Air supplies no complete inventory or guarantee of future wake.
No changes apply to IRC or the scheduler.
A past tool result still does not establish a future wake.

A hosted probe on Windows with the OMP patch on `02ff784275` and an in-memory
model returned `end_turn`, then registered a waking job that failed. The client
received the start marker, the failure message, the second assistant answer and
the end marker, then the service returned to idle. The same NDJSON probe
without the opt-in retained the failure for the next prompt.

In a detached Windows probe with a local model, the client disconnected after
the prompt returned. At 65 seconds only a passive job held the session past
the 60-second cleanup floor. A waking job started at 70 seconds, the passive
job settled at 73 seconds and the waking job failed at 82 seconds. The model
received the failure without a client prompt. The use count fell to zero and
the service unloaded the session about 143 seconds after disconnect.
This exercises work after the prompt returns. A blocking OMP `wait()` inside
an open prompt is a separate case covered by the foreground session use.

### OMP prompt boundary

OMP 19.6.1 at `e9f058d0dc`, 22 December 2026. A source build ran the real
`AcpAgent` with NDJSON transport and a deterministic model in an isolated Bun
process. The native regression suite passed 136 cases with two skipped.
The probe did not exercise the Gorynych host or GUI.

| Time in the ACP trace | Native observation | Client observation |
|---|---|---|
| 308 ms | After answer 1, `waitForIdle()` returned with the run still active. Only the waking job appeared in `wakeSources.jobs`. | The original prompt remained open. |
| 1,419 ms | After a queued handoff, model call 2 saw the job failure. | Answer 2 arrived before `end_turn` at 1,432 ms. |
| 2,453 ms | Both the passive job and a waking job registered **after** the response had settled. The model call count stayed at two. | No late result or task inventory appeared. |
| 2,625 ms | A manually enabled scheduler invoked call 3. It saw the late failure in context. | Neither answer 3 nor a new turn boundary appeared on the wire. |

The bridge's `deferAgentInitiatedTurns` checks whether a prompt is absent,
settled or cancelled. A held IRC message in a separate native probe produced
a `woken` receipt and positive `hasWakeAfterTurn()` before any model call.
An eligible child can also keep a run open and finish without another call.
Treat run liveness, model activation and forwarding as separate observations.

The conductor observes live root `tool_call_update.rawOutput.details.async`
with a nonempty `jobId` and `state: "running"` during a prompt. It records
only that such a job was seen, bound to the connection. Starting a new
foreground interval clears the observation. Neither a job ID nor a claim
that the job remains active is exposed. Parent reports and assignment
diagnostics surface this limitation without changing idle cleanup.

Before enabling autonomous wakes, the bridge would need a session-lifetime
forwarder and explicit rules for lifting deferral. Subscribe separately to
job, child, queue and scheduler changes. AIR could project observed tasks
after negotiation. The current Gorynych AIR path covers Claude ACP and Codex
ACP only. A tool result can correlate a job with its launch but cannot replace
an initial inventory or subsequent updates.

### Claude SDK observations

An isolated probe used CLI 2.1.353 and SDK 0.3.353 with a loopback model on
22 December 2026. These observations cover the native boundary only.

- `PostToolUse` and the SDK user message's `tool_use_result` exposed
  `id`, `recurring`, `durable` and `nextFireAt` for CronCreate, `id` for
  CronDelete and `jobs` for CronList. ScheduleWakeup returned `scheduledFor`
  without an ID. The Stop inventory included that wake as a one-shot before
  the turn result. Treat the observed untyped `loop` and `next_fire_at`
  fields as version-specific. Do not rely on them for identity.
- Monitor produced a `task_started` of type `local_bash` with `tool_use_id`.
  The tool response exposed `taskId`, Stop listed the task as `monitor`
  in `background_tasks`, and the follow-up notification carried `origin`.
  Compare these IDs before treating two representations as separate jobs.

In a direct streaming SDK probe, ScheduleWakeup took the session from idle
to running and invoked the model without another client prompt. The following
Stop reported an empty schedule inventory.

### Failure and cancellation

The same probe injected HTTP 400 responses after a successful ScheduleWakeup.
The session returned a result and went idle without Stop. CronList still
showed the job. A Stop-only observer misses this registration. Conversely,
`ScheduleWakeup({stop: true})` reported a count without identifying the
removed job. Do not remove an arbitrary one-shot on a count alone.

The SDK resolved `query.stopTask(cronId)` successfully while CronList still
listed that job. Omit the optional [tool cancellation capability](https://agentclientprotocol.com/protocol/v2/tool-calls#cancelling-tool-calls)
unless cancellation works. Display and retention can operate independently.
The probe also observed a v1 AIR Monitor task and separate autonomous turns.

For the [service](../src/Gorynych.Service/SessionFeed.cs), an unknown
snapshot preserves a previous hold but cannot establish one. A nonempty
[valid snapshot](../src/Gorynych.Acp/Hosting/BackgroundWorkSnapshot.cs)
counts even with an unfamiliar reference type. Test both a first registration
followed by failure and an already observed registration followed by lost
evidence. Test eventual release after cancellation as well.

### Execution and restoration

On upstream Claude ACP 0.119.0, a successful session-only recurring CronCreate
was followed by v2 `idle` with `background: []`. After `session/close` and
`session/resume`, CronList returned the same future job ID. Restoration is
possible even when the tool text warns that the job dies on exit.

The [v2 adapter draft](https://github.com/agentclientprotocol/claude-agent-acp/pull/1896)
at `4228943` listed `_claude/scheduled` for the observed CronCreate, including
alongside a Monitor. An adapter test covers deleting one of two schedules
and clearing the other on an empty Stop inventory. A live probe with the
loopback model retained a provisional ScheduleWakeup after an error skipped
Stop. In a separate run, the session entered running with the same
schedule ID without a new client prompt. Stop cleared the ID before idle.
Cold resume still reported an empty list before the first Stop.

The [host regression](../tests/Gorynych.Tests/UpstreamAirTasksTests.cs)
uses a scripted upstream with that item alone. It checks retention across
client detach, missing evidence and conductor restart with the original host
alive, then retirement after an explicit empty list. This does not exercise
the native scheduler or rebuild its inventory after process loss.

A separate hosted probe on 22 December used Gorynych `3a35105`, local
Claude ACP integration `6adcc45`, the native CLI and a loopback model.
Both v2 state updates and v1 session list metadata carried the same schedule
ID. The probe detached all session clients and used a one-minute idle timeout.

| Time since detach | Observation |
|---|---|
| About 60 seconds | The idle control was unloaded. The scheduled session was idle on the same host with the same native PID. |
| 69.405 seconds | The one-shot invoked the model autonomously before client reattachment. The final idle snapshot had an empty background list. |
| After the deadline | A second session deliberately closed before the same deadline had no observed firing. CronList after cold resume excluded the overdue one-shot. |

Two more probes resumed the session on a new PID before the deadline.
A recurring job kept its ID, but the list changed from empty to populated
only after the first Stop. A one-shot with an initially empty list fired
without a new prompt while the client remained attached. This demonstrates
that a restored schedule can be active while invisible to the service.

**Confirmed failure after cold resume.** A paired test restored two one-shots
with the same deadline on new processes. Both reported idle and an empty
list. Neither received another prompt before the deadline. The configured
unload delay was six seconds with a 60-second cleanup floor.

| Client after resume | Result |
|---|---|
| Detached before the first Stop | At 60.066 seconds the service had unloaded the session and the process was gone, 89.4 seconds before the deadline. No wake occurred. CronList after the deadline was empty. |
| Remained attached | The model ran autonomously 1.043 seconds after the deadline. |

The draft protects registrations observed in the live query. A restored
registration needs discovery before cleanup can safely rely on the inventory.
Reporting unknown alone cannot acquire a fresh hold. None of these probes
checked delivery to a Gorynych parent.

### Can the adapter discover restored timers before Stop?

The public [TypeScript SDK](https://code.claude.com/docs/en/agent-sdk/typescript)
declarations checked in 0.3.353 and 0.3.355 expose `session_crons` on Stop
and SubagentStop. Neither SessionStart nor the initialization response in
0.3.353 supplies it. Reinitialization returns the same response type.
`backgroundTasks()` moves work to the background and cannot query schedules.

In the detached probe's isolated transcript the historical CronCreate result
included `nextFireAt`. Reading that fixture through SDK 0.3.353
`getSessionMessages` returned a tool result containing the job ID without
that structured timestamp. The original creation record was still present
after the deadline when CronList was empty. History cannot establish whether
the runtime restored, deleted or expired a job. Do not reconstruct a live
inventory from tool text or inject a model prompt to discover it.

The preferred upstream change is a read-only inventory of restored schedules
after native restoration, with changes ordered against registration, firing
and removal. A snapshot before restoration finishes must be distinguishable
from an authoritative empty one. Include stable IDs, recurrence and next
fire time when known. No prompt text is needed. Publish current references
after replay and before the first idle snapshot that permits cleanup.

A narrower mitigation for previously observed one-shots would require
retaining the last confirmed deadline across process changes. Treat it as
a bounded cleanup precaution only. Scope it to the native session and job,
clear on authoritative removal, and recheck after the deadline and grace.
It cannot cover timers created elsewhere, unknown times or later recurring
ticks. A stale record could retain a process unnecessarily. This mitigation
is not implemented. Test deletion, clock changes, closed sessions, explicit
Stop and a no-timer control before considering it.

[Claude's scheduling limitations](https://code.claude.com/docs/en/scheduled-tasks#limitations)
distinguish restoration from execution. A restored recurring job skips missed
runs. A one-shot already past its deadline is excluded from restoration.
Background Bash commands and monitors do not restart on resume. In the original incident, the parent
was unloaded before its one-shot deadline and reopened hours later. Protect
the opportunity to fire even if the schedule itself can be recovered.

### Monitor and client display

The hosted v2 client received the Monitor tool announcement before its
background reference. The trace recorded 12 follow-ups while monitoring,
then a completed tool call before removal from the list. The client received
no per-call cancel capability in this run.

In the inspected Zed fork, `AcpThread::reported_background_count` takes the
length of the complete list or falls back to the known subset. The thread
view's `render_activity_status_label` displays the count only with idle
foreground activity and a positive count. An autonomous turn can therefore
hide the label while the Monitor remains registered. This is a source-level
explanation to test. No visible GUI rendering was observed in the probe.

Upstream evidence for Claude ACP as of 22 December 2026:

- [PR #1504](https://github.com/agentclientprotocol/claude-agent-acp/pull/1504)
  reports a live empty Stop snapshot followed by a recurring CronCreate entry.
  Its proposed v1 opt-in does not cover v2. A cold load may have to wait for
  the next Stop before it learns the inventory.
- [PR #1753 and review](https://github.com/agentclientprotocol/claude-agent-acp/pull/1753)
  distinguish shared SDK capture from protocol-specific presentation. The
  review points out that filtering all ambient tasks can discard a Monitor
  started by a tool. Test this case on both surfaces. Neither proposal proves
  what a deployed build sent.

## Locating a missed continuation

1. Reproduce in a disposable session. Record harness, adapter and service
   versions, negotiated ACP version, process instance and clock. Use one job
   with a controlled release and a unique result. Keep the foreground idle
   past the unload deadline with no attached client. Avoid polling through a
   prompt, which would itself wake the agent.
2. Record native registration, recipient, exit or firing, queued result and
   the next model turn. Compare with cancellation and an unrelated passive
   job. If the harness never promises a wake, correct the model of the
   feature. If it promises one but never delivers while loaded, inspect the
   harness. Check the actual SDK payload before blaming the protocol.
3. Compare raw AIR or v2 updates with native evidence. Check announcement
   before reference, stable IDs, ordering and the final removal. A native
   source missing here points to the adapter or a protocol limitation.
4. Compare host state after reconnect, conductor holds and idle cleanup with
   the incoming updates. A known live dependency lost here points to
   Gorynych. Repeat with host rotation, unknown snapshots and delayed follow-up.
5. Compare the client stream and badge with service state.
   [FilterV2Background](../src/Gorynych.Service/SessionFeed.V2Subagents.cs)
   folds display terminals into text and filters unannounced children.
   A filtered inventory can become partial or absent. Check the actual
   Monitor tool reference separately. A correct hold can coexist with a
   missing badge.
6. Trace the new turn through report capture, assignment generation, mailbox
   acceptance, delivery and the parent's next response. If the parent received
   the report, inspect its interpretation and the next check it arranged.
   Acknowledging a report does not schedule future work.

Start with [native smoke and idle-unload tests](session-activity.md#native-idle-unload-regression),
[AIR mapping tests](../tests/Gorynych.Tests/UpstreamAirTasksTests.cs) and
[host unload tests](../tests/Gorynych.Tests/BackgroundUnloadHostTests.cs).
Live observations are transient. A transcript alone cannot reconstruct a
missing snapshot. Keep sanitized event sequences for regressions.
