# Will this assignment continue?

Design and implementation status, 22 December 2026.
[Current observations and probes](background-continuations.md) describe
what each adapter can establish today.

## Implemented scope

The conductor reports **session-level** evidence at delivery preparation
and exposes a fresh assessment through [assignment diagnostics](service-protocol.md#passive-assignment-diagnostics).
It does not claim that a particular result has an observer. The narrower
assignment and result scopes below remain design goals.

* An eligible queued local mailbox head gives `pending`. Steering, in-flight
  handoff, remote origin and outstanding consent do not establish this.
* A live Claude ACP snapshot with `_claude/scheduled` on the current route
  gives `armed`. A terminal or a retained resource hold alone gives no such
  assurance. An unconfirmed wake observed by the adapter need not have an ID.
* An empty eligible mailbox gives `none` for that producer alone. No adapter
  currently establishes complete negative coverage across all producers.
  The combined state stays `unknown` without positive evidence.
* A hold, adapter stop or required input takes priority. No status releases
  a hold, prompts a model or changes an assignment.
* A structured OMP running job seen during the latest observed prompt adds a
  warning about delayed results. This observation is neither an inventory nor
  an instruction to keep a process loaded.

Delivery records preserve these observations for retries. A live read can
therefore differ from a report. A queued delivery remains subject to ordinary
admission and error handling. No timing or delivery guarantee is implied.

## The question at handoff

A child starts a remote build and ends its turn. The parent needs to know
whether someone will check the build result. The service also needs to know
whether unloading either session will interrupt that check. These decisions
can have different answers.

Keep the existing units of work. An ACP foreground interval ends at idle.
The next interval can start autonomously. A Gorynych assignment can span both
intervals, multiple messages and several checks. Only the participants change
its outcome. Do not extend a prompt until all background work finishes.
A long-lived server could keep it open indefinitely.

Use the [ACP v2 background inventory](https://agentclientprotocol.com/protocol/v2/prompt-lifecycle#background-work)
for resource observation. Respect v1 AIR's narrower coverage. Neither surface
currently establishes who will consume every result. An AHP automation run
applies only to an actual automation. See the [standards comparison](background-continuations.md#what-ends).

## Independent observations

| Question | Authority | Scope |
|---|---|---|
| Is the agent working or waiting for input now? | Existing foreground activity | Session instance |
| Would automatic cleanup interrupt something? | Active uses, resource inventory and retained holds | Owning process and session |
| What could start the next turn? | Harness registration, delivery queue or Gorynych mailbox | Recipient and trigger |
| Has the delegated work succeeded, failed or stopped? | Explicit assignment transition | Assignment ID and generation |

For each source record the owner, recipient, trigger, lifecycle, whether it
needs a live process, and the evidence tying it to a result, if any. Preserve
native IDs when available. Scope them to the host, process and session instance.
Use a delivery ID for a durable service message. Separate source identity from
the identity of each firing. A recurring registration can remain armed while
one occurrence is queued. A tool without an ID can establish existence without
establishing which registration later disappeared.

Track three distinct scopes when answering a question.

* **Session.** Can anything start another turn for this agent?
* **Assignment.** Is there a source tied to this assignment generation?
* **Result.** Is someone observing this specific job or request?

Narrow the scope only on evidence such as a directed response to an identified
request or a native job and its registered completion recipient. Mere creation
during a turn, matching prose or membership in the same session is insufficient
to claim that a particular result is covered. An unscoped timer may be shown as
a session timer. The parent still needs to decide whether it covers the build.

## Continuation states

These are assessments at an observation boundary. For parent reports the
question is whether a new foreground interval can start after this one ends.
Recompute at that boundary. Some triggers can only extend an open request.
For example, [OMP](background-continuations.md#omp-prompt-boundary) can run
the model twice inside one ACP prompt. Do not carry that eligibility across
`end_turn`. A result stored for the next input cannot supply that input.

Check the native runtime, the active bridge policy and the delivery route
separately. A native invocation invisible to ACP may still do work. It gives
no assurance that a parent will receive the answer. A positive native wake
receipt under a hold cannot establish pending. A negative native job inventory
cannot establish none while a separate scheduler may be active.

| State | Required evidence at the requested scope | Parent interpretation |
|---|---|---|
| `pending` | An eligible follow-up awaits consumption and can start a turn without further input. | Avoid a duplicate prompt for that result. |
| `armed` | A live registration can initiate a turn on a specific event. | Identify the event and recipient. It may never occur. |
| `none` | All relevant producers affirmatively exclude both conditions, with no gaps or unresolved handoff. | Further work requires new input or a new observer. |
| `unknown` | The evidence does not establish any of the above. | If the result matters, verify who will check it. |

Resolve each scope separately. Among eligible sources, pending takes precedence
over armed. Keep both in the underlying observation. Positive evidence survives
incomplete coverage of other producers. With no eligible source, require a
complete, current negative observation for **each** applicable producer before
returning none. This includes native follow-ups, in-flight delivery and service
queues. Unsupported capabilities, lost ordering or an unclassified source that
might cover the result yield unknown. No minimum adapter version alone proves
completeness. Most current adapters will often return unknown.

A parent waiting for a child which itself needs the parent's reply has no
independent trigger in that dependency. An open child, a terminal, a message
already consumed as steering, or the possibility of receiving future mail
does not qualify. A queued item that only enriches the current turn does not
qualify either.

**Delivery restrictions take precedence.** Show an explicit hold, cancellation
or required input before any expectation of progress. A retained message under
a hold is deferred. Keep the underlying record and recompute eligibility when
the hold is released. Never release a hold, retry a side effect or reopen a
terminal assignment to make an assessment come true.

## Transitions and ordering

| Observation | Action |
|---|---|
| Registration succeeds | Record the source immediately when structured evidence permits. Acquire a process hold if required before publishing idle. |
| A job exits | Finalize the resource. Check independently for an eligible queued result, an already running follow-up, or cancellation. |
| A source fires | Keep the handoff protected until the recipient consumes it or delivery is resolved. A known follow-up may go directly to running. |
| A turn starts | Consume only the matching occurrence. Recompute the next-turn assessment. Unrelated work and later ticks remain eligible. |
| Stop or another authoritative snapshot arrives | Reconcile only the producers and scope it covers. A repeated idle is not another completed turn. |
| Cancellation, expiry or delivery failure is confirmed | Remove affected occurrences. Keep unrelated registrations. Surface failure through existing paths. |
| An update is missing, malformed or out of order | Invalidate unsupported claims. Preserve prior resource holds until authoritative release. Do not create a hold from missing data alone. |
| Reconnect to the same live host | Recover current inventory and holds before considering cleanup. Ignore stale responses and history replay. |
| Process exits or cold resume starts | Retire process-local observations. Reconcile durable messages separately. Rediscover native registrations before claiming complete coverage. |

Apply the [activity epoch and revision rules](session-activity.md#reconciliation)
to live observations. A scope assessment must use a consistent view of delivery
and native activity. If the view changes during collection, refresh it or
return unknown. Do not infer a handoff from two adjacent timestamps.

### Cleanup

Use the same resource test for automatic idle unload and migration off a stale
host. A process-local schedule needs a hold even if its definition can be
restored later. A service message that can reopen a saved session needs no
native hold by itself. A passive terminal can require a hold without producing
a wake. An unsupported adapter with no positive evidence follows existing
cleanup policy.

When the last resource clears, start the existing grace interval at removal.
Check for new uses, queued local delivery and foreground activity again under
the lifecycle gate before closing. Grace covers a race and supplies no evidence
of a future turn. Explicit close, Stop and shutdown retain their own semantics.
No new watchdog, polling prompt or scheduler is proposed.

## Reports and clients

1. Keep the original result and assignment outcome intact. Distinguish the
   turn boundary from a later observation at delivery preparation.
2. Before presenting a delayed report, distinguish historical evidence from
   current knowledge. A newer generation, a consumed result or a retired host
   invalidates advice to wait based on the old observation. If a refresh would
   require reopening the session, label the observation historical.
3. Keep service-started turn reports, explicit messages and outcome notices on
   their existing delivery paths. Keep current authorization, recipient,
   deduplication and restricted-preview rules. A continuation grants no new
   authority. Never include a timer prompt, command output or raw tool input
   in the status summary.
4. For [self-started turns](delegation-and-task-lifecycle.md#reports-for-self-started-turns),
   the current successful-turn suppression based on observed background work
   deserves a separate migration. A passive or unrelated job can suppress the
   only useful update. Before changing that policy, test that an unresolved
   result remains visible, including when a previously armed source disappears
   without a later report. Do not introduce any new suppression here.

### A terminal outcome needs a delivery path

Reproduced with a temporary variant of
[`AutonomousTurnIncludesAssignmentOutcomeAndSuppressesAcceptedParentMessage`](../tests/Gorynych.Tests/UpstreamAirTasksTests.cs)
on base `3a35105`. Use the scripted Claude ACP v1 AIR `summary` case, announce
an unrelated shell before the autonomous turn, and keep it live while the
child records `completed` and ends successfully. Finish the shell, restore the
archived parent, reconcile notices and queue deliveries. The report remained
`retained` and the parent mailbox was empty. The unmodified case checks that
the summary is stored and that no duplicate notice exists. Those checks alone
also pass when the only delivery path is lost.

[Native capture](../src/Gorynych.Service/Conductor.Reports.cs) now restricts
background and queue suppression to intermediate results without an outcome.
[Delivery](../src/Gorynych.Service/Conductor.ReportDelivery.cs) requires a
pending report. [Recovery](../src/Gorynych.Service/Conductor.AssignmentNotices.cs)
keeps pending notices eligible when a legacy report was stored only. See
`NativeAssignmentOutcomeReachesParentDespiteOtherWork` and
`RestartKeepsFallbackForStoredOnlyNativeOutcome` for the regression tests.

Invariant for an eligible terminal outcome with reporting enabled:
until an existing delivery or deduplication rule settles the outcome, retain
one durable path to the parent for the same assignment, generation and revision.
A stored-only report cannot discharge the fallback by itself. Keep a report
eligible for delivery or keep the notice outstanding. Preserve explicit holds,
accepted parent messages, prior notices and uncertain handoff protections.
Test both normal settlement and restart between publication and acknowledgement,
with background work, queued mail, and neither. Assert the parent's actual
receipt after release as well as absence of duplicates.

Example parent summaries for an open assignment:

| Evidence | Suggested text |
|---|---|
| Eligible result queued | The child has a build result queued for its next turn. |
| Matching registration | The child will be notified when this build exits. |
| Unrelated background work | The child is idle. A monitor is active. No automatic check of this build is confirmed. |
| Complete negative evidence | The child is idle with no pending wake. Send new instructions if work remains. |
| Partial evidence | The child ended its turn. Automatic continuation is unconfirmed. Check who will review the result. |
| Held | Delivery is paused by the user. The queued result has not been processed. |

For the GUI, keep foreground activity and the existing resource badge separate.
Show the trigger and recipient in details when known. Show a scheduled time
only when supplied by the harness. A missing badge cannot establish inactivity.
An idle row must not imply assignment success. Surface requests for input and
holds ahead of passive activity.

For a future implementation use existing [ACP extension points](https://agentclientprotocol.com/protocol/extensibility)
and negotiated activity snapshots. Leave standard foreground and background
semantics intact. Older peers keep existing behavior. No new method, serialized
ACP enum or capability is assigned here. First verify the evidence each adapter
can provide and how clients preserve it through projection.

## Acceptance cases

| Trace | Expected decision |
|---|---|
| Child submits an external build, sends progress and ends. Parent sets a one-shot check. | Child result coverage is unknown without an observer. Keep the parent loaded for its own timer. Its firing starts a separate turn. |
| Timer created, next model request fails before Stop | Keep the observed registration. Surface the turn failure. |
| An unrelated monitor outlives a failed build | Preserve the monitor. Do not claim that anyone will check the build. |
| Two jobs, one queued result and one future registration | Session pending. The other job remains armed. Consuming the result leaves the latter intact. |
| Last job removed immediately before follow-up | Honor the handoff or cleanup grace. Do not report a second completion on a repeated idle. |
| A later prompt consumes the queued item as steering | Clear its pending status without predicting another turn. |
| Assignment reopened before an old report arrives | Retain historical evidence for the old generation. Do not advise waiting on it for the new one. |
| Reconnect loses inventory after a positive observation | Live assessment unknown, prior resource hold retained. A fresh complete empty inventory releases that hold. |
| Cold resume returns an empty background list before discovering a restored timer | Wake coverage unknown. Record the adapter gap. Do not claim the missed deadline will be replayed. |
| Client detaches after cold resume before the first Stop | [Currently fails](background-continuations.md#execution-and-restoration). Require the restored one-shot to survive idle cleanup and fire without a prompt, as in the attached control. Verify that a session with no restored work can still unload. |
| Monitor emits an event and the foreground becomes active | Preserve the registration. A foreground label replacing the resource count is not evidence that the subscription ended. |
| Codex records a native child notification while idle | Context delivery alone is insufficient for pending. Check [the active native mode](background-continuations.md#codex-delivery-and-activation) and the target thread. Never transfer this inference to Gorynych children. |
| Codex v2 clears a child from background and reports running 15 ms later | Allow cleanup grace. Measure activation by a new parent turn that consumes the result. Do not use the observed delay as a timeout. |
| Async hook adds context to the next eligible request | Treat the hook as a context producer. Require separate evidence for the trigger that starts that request. |
| Parent and child both need a reply from the other | Show the dependency. Neither side has an independent trigger from that exchange. |
| User stops a session with mail in flight | Preserve the hold. Do not turn mail acceptance into a claim of autonomous progress. |
| OMP job extends an open request, then the bridge defers further turns | Count the extra model call inside the same foreground interval. Reassess after settlement. Keeping the process alive cannot lift deferral. |
| Scheduler invokes a model without forwarding its answer | Record native activity if observed. Mark delivery to the parent unconfirmed. Avoid retrying the underlying action. |
