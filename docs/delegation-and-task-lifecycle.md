# Delegation, task obligations, and session wake-ups

## Status and scope

**Design direction agreed on 17 November 2026; implementation proceeds in separate iterations.**
This records the discussion following the background-work and host-lifecycle fixes.
It is a reference for implementation and review. Conceptual record and event names below
are not necessarily API names; the linked service documentation defines current contracts.

**Implementation status:** iterations 1 through 3 are built and reviewed; iteration 4 is
implemented and awaiting independent review. The current contracts are
[explicit delegation](messaging.md), [report delivery and retrieval](service-protocol.md#reports),
[report storage](report-storage.md), and reply waits and reminders in [messaging](messaging.md#explicit-reply-expectations).
Iteration 5a now has participant-managed explicit assignment outcomes; trusted user-control
cancellation and later continuations/supervision remain separate work.

Gorynych sessions are persistent conversations. The user can talk to a child
directly, peers can exchange questions, and native background work can outlive a
foreground turn. A coordinator with two reviewers and four coders therefore needs
more information than whether each session is running or idle.

The objective is to account for unfinished work: who owes an action or a response,
what can resume it, and who is informed when progress stops. This does not prove
that an agent's solution is correct or force an agent to complete arbitrary work.

## Contents

- [Decisions and rationale](#decisions-and-rationale)
- [Standards and existing mechanisms](#standards-and-existing-mechanisms)
- [Independent state dimensions](#independent-state-dimensions)
- [Obligations and dependency edges](#obligations-and-dependency-edges)
- [Events, guards, and transitions](#events-guards-and-transitions)
- [Automatic results and explicit outcomes](#automatic-results-and-explicit-outcomes)
- [Waiting, wake-ups, and escalation](#waiting-wake-ups-and-escalation)
- [Cancellation, restart, and recovery](#cancellation-restart-and-recovery)
- [Safety and liveness properties](#safety-and-liveness-properties)
- [Scenarios and acceptance criteria](#scenarios-and-acceptance-criteria)
- [Implementation sequence and open decisions](#implementation-sequence-and-open-decisions)
- [References](#references)

## Decisions and rationale

The following are the agreed direction:

1. **Keep automatic child reports.** Prefer an extra report to losing a needed
   result and leaving the team asleep. A peer- or user-initiated turn is not, by
   itself, a reason to suppress a report that would otherwise be generated.
2. **Distinguish delegation from conversation.** Add explicit delegation to an
   immediate child, checked against the service's stored relationship. An ordinary
   `send_message` is not delegation and does not grant user authority.
3. **Represent obligations explicitly.** Ending a turn does not complete an
   assignment or answer a peer's outstanding question. Completion needs an explicit
   outcome; legitimate waiting needs a registered reason and continuation path.
4. **Use observable dependencies for wake-ups.** In particular, an explicit wait
   for a reply identifies the message and recipient. The service can compare that
   obligation with the recipient's activity before deciding whom to wake.
5. **Keep execution, assignment status, and waits separate.** A session can work
   while awaiting a colleague and a background build. Waiting is not a global
   prohibition on other work or incoming messages.
6. **Make stalled progress visible.** Unresolved waits have an event and a bounded
   review/escalation path. Repeated reminders must not become an infinite model loop.

Automatic-report eligibility retains existing explicit opt-outs, such as
`report: false`, and safeguards against recursive report chains. The new design
does not expand an opt-out into a report, nor does it authorize reports to be
discarded silently. Archived or unavailable recipients need the failure policy
described below.

An initially attractive alternative was to suppress peer-only turn reports and
require the child to publish important revisions explicitly. Two reviewers expose
its weakness: both send an initial review, wake on each other's replies, agree on a
changed conclusion, and forget to publish it to the coordinator. Origin alone does
not establish that the revised result is irrelevant. **That filtering proposal,
including blanket exclusion of user-initiated child turns, was superseded.**

## Standards and existing mechanisms

Standards were checked on 17 November 2026:

- [ACP v1 extensibility](https://agentclientprotocol.com/protocol/v1/extensibility)
  remains the wire boundary. Custom fields belong in existing `_meta` extension
  points; custom methods are `_`-prefixed and capability-negotiated. This document
  adds no root fields to ACP types and does not negotiate ACP v2.
- [MCP Tasks 2026-07-28](https://github.com/modelcontextprotocol/ext-tasks/blob/main/specification/2026-07-28/tasks.md)
  is the closest lifecycle reference: durable task identity, explicit operational
  outcomes, and deferred result retrieval. The extension repository labels that
  schema Stable. It does not define agent parentage, delegated authority, peer
  dependency routing, or when to wake an LLM. A later wire proposal must explain its
  mapping or extension; full adoption is not a prerequisite for recording this model.

The implementation baseline for this discussion is `1ee67976e4d37e907bada6c492be667a9aaf6f51`:

- [Messaging](messaging.md) has durable acceptance, correlated replies, queued
  ordinary turns and automatic wake. Acceptance is not model consumption or an
  answer. There is currently no managed wait-registration tool. Inter-session
  messages do not steer a running turn, even for steer-capable adapters.
- [Child reports](service-protocol.md#reports) describe turn outcomes, use a bounded
  final-text preview, and currently have failure/archival limitations. Broad report
  delivery is a baseline to preserve; durable full-result records are future work.
- [Session activity](session-activity.md) separates foreground activity from full
  and partial background observations. Unknown is not confirmed idle or empty.
  Background retention protects processes; it does not promise a model will resume
  when the work ends.
- [Steering](steering.md) already defines user-facing steering mechanisms and
  recovery rules. Extending managed messages to steer is separate future work.

Existing contracts remain authoritative until an implementation updates them.

## Independent state dimensions

Use a product of small state machines rather than one session-wide `waiting` flag.
The following assignment states are a **proposed representation**, not a finalized
storage schema:

| Dimension | Values or observations | Meaning |
| --- | --- | --- |
| Assignment | `open`, `blocked`, `completed`, `cancelled`, `failed` | Whether a particular delegated obligation remains and why |
| Foreground execution | Existing `running`, `idle`, `requires_action`, or unconfirmed observation | Whether work is executing now; never inferred from a final sentence |
| Native background | Full/partial observed references, confirmed empty, or unknown | Evidence about native work, with existing retained holds |
| Dependencies | Zero or more individually registered waits | What this assignment or session expects from messages, tasks, native work, or people |
| Availability | Existing maintenance, user stop, permissions, transport and interactivity constraints | Whether automatic execution is currently allowed |

`open` is an outstanding obligation, not a claim that the CPU or model is busy.
`blocked` means a recorded obstacle has been exposed to its owner, not permission
to forget the assignment. Terminal assignment states are explicit outcomes; they
do not erase late messages or results from history.

```mermaid
stateDiagram-v2
    [*] --> Open: authorized delegation is admitted
    Open --> Blocked: record obstacle and notify owner
    Blocked --> Open: obstacle resolved and continuation authorized
    Open --> Completed: explicit completion and result recorded
    Open --> Cancelled: authorized cancellation
    Blocked --> Cancelled: authorized cancellation
    Open --> Failed: definitive failure outcome recorded
    Blocked --> Failed: definitive failure outcome recorded
    Completed --> [*]
    Cancelled --> [*]
    Failed --> [*]
```

Foreground turns and waits change independently of this diagram. `turn ended`,
`reply accepted`, and `background became empty` have no implicit edge to
`completed`. Reopening or superseding a terminal assignment requires an explicit,
correlated decision; a stale timer cannot do it.

## Obligations and dependency edges

The service owns identity, correlation and transitions. Model-written text cannot
impersonate a parent or invent a service-observed transition.

Parent-authored delegation continues the user's authorized assignment. It grants
no new authority, cannot override user restrictions, and must be identified by
service-verified metadata rather than a sender-supplied label. An explicit review
scope remains read-only unless the user authorized more. Wake-up messages inherit
the same limits.

An authorized spawn's initial prompt is the first delegated assignment: establish
the parent/child relationship and assignment before dispatching that prompt.
Existing sessions need an explicit admission/migration policy; do not reconstruct
open work from historical final text and start watchdogs for all of it. A later
direct user prompt does not implicitly complete, replace or relabel an existing
assignment, although an explicit user stop or task change must be respected.

| Conceptual record | Required meaning |
| --- | --- |
| Assignment | Stable ID; owner/parent and child; scope and authorization reference; originating request; revision; status and outcome/result references |
| Execution | Session and native/service turn identity; triggering cause; related assignments/messages; known acceptance/consumption evidence |
| Wait | Stable ID and generation; waiter; assignment if applicable; kind and concrete target; reason; state; next review; wake/escalation receipts |
| Result/report | Stable immutable ID; child and recipient; assignment/turn/message correlation where known; initiator; turn outcome; separate assignment outcome; complete text or exact retrieval reference |

Initial wait kinds can cover a correlated reply, a child assignment, native
background work, user input/permission, and an external event. A bare `send_message`
does not create a reply obligation: notifications need no acknowledgement. A sender
must explicitly declare that it awaits a response to message M. The service checks
that M belongs to that sender and names the expected recipient. Unsupported or
evicted references fail visibly rather than creating an unresolvable edge.

The partial graph has sessions, assignments and concrete event references as
nodes, with registered waits as edges. It covers declared dependencies, not every
semantic dependency in an agent's reasoning. The service can identify `A waits for
B`, inspect B's activity, and recognize a direct mutual wait. General cycle
detection is optional; a bounded review path also handles longer cycles and missing
replies without claiming to understand the task.

The number of simultaneous assignments per session, ownership transfer, and
cross-service waits remain open. Correlation must not assume that one persistent
session has exactly one task forever.

## Events, guards, and transitions

This table is the proposed reducer contract. Updates, resulting obligations and
durable delivery intents must commit consistently before success is acknowledged.
The exact transaction/outbox mechanism remains an implementation decision.

| Event | Guard/evidence | State change and required effect |
| --- | --- | --- |
| Admit delegation | Caller is the stored immediate parent; existing scope, approval and mode checks pass | Record assignment and enqueue its execution. Otherwise refuse before delivery with an actionable error pointing peer conversation to `send_message`. |
| Start execution | Delivery is eligible under existing gates; no duplicate dispatch claim | Record execution cause. Preserve all unrelated assignments and waits. |
| Accept or consume additional input | Trusted service metadata; distinguish queued, adapter-accepted and consumed where observable | Correlate the input; do not replace the original obligation or declare another input consumed without evidence. |
| End execution | Confirmed turn end and available outcome | Record and automatically report the eligible turn outcome, including error or absent final text. Keep unfinished assignments; evaluate continuation obligations. |
| Register wait | Owned, valid target and defined continuation/review policy | Add a wait edge. Permit idle while awaiting that event; continue accepting other input. |
| Accept correlated reply | Reply ownership validated; awaited message matches | Make the response available and resolve the response wait with a durable delivery/wake intent. Reading and applying the reply remain subsequent work. |
| Observe background transition | Valid native reference and snapshot semantics | Reevaluate related waits. Work disappearance is not proof of successful build or task completion; unknown does not resolve the wait. |
| Record blocked outcome | Agent or service identifies a specific obstacle | Record obstacle and notify owner. Preserve applicable dependencies and existing approval handling. |
| Record explicit completion | Assignment is open with the correct revision; result/outcome recorded | Mark `completed`, preserve full result, notify owner, and dispose or transfer remaining obligations explicitly. A blocked assignment first records resolution of its obstacle. |
| Cancel or pause | Existing authorized user/owner operation | Cancel the assignment or suspend automatic continuation as specified by that operation; invalidate obsolete wake intents. A turn cancel alone must never provoke immediate automatic retry. |
| Review deadline fires | Same unresolved wait generation; fresh activity, reply and availability check | Wake the responsible actor, reschedule a justified review, or expose a blocked/escalated outcome. Never infer task success. |
| Lose transport or host | Connection loss, then authoritative recovery evidence if available | Keep uncertainty and obligations. Reconcile surviving turns before scheduling new work; report definitive failures without duplicating an uncertain prompt. |

Completing one assignment must not silently discharge a reply owed to another
session. Conversely, receiving a peer reply closes a response dependency, not the
review or coding assignment that motivated it. A partial answer can lead to a new
explicit wait; it cannot extend the old wait invisibly.

## Automatic results and explicit outcomes

An automatic report means "this turn ended with this outcome". It is distinct from
the explicit claim "assignment X is complete". Both error/cancellation reports and
turns with no final text matter to the parent.

Keep report delivery independent of whether the turn began with delegation, peer
conversation, a direct user prompt or a later reminder, subject to existing report
opt-outs and recursion safeguards. Mark the cause and assignment correlation;
uncertain relevance favors delivery. There is no mandatory duplicate `send_message`
for an ordinary child result.

Preserve the full result before acknowledging its publication. A preview must say
that it is truncated and link to that exact immutable result, not "the child's
latest message". A later revised review gets a new result ID even after explicit
completion. It remains visible and reportable; it does not silently reopen a
cancelled or completed assignment.

Blocked or archived recipients require a durable pending notice or a visible
delivery-failure/escalation outcome. The existing log-only report drop is not the
future reliability contract. Restoring an archived session must not itself restart
cancelled work. Retention limits and report opt-outs must produce an explicit
policy outcome rather than losing a previously accepted obligation.

Completion is the agent's explicit claim. It is not proof of correctness, parent
acceptance, successful tests, or absence of intentionally running dev servers.
Exact tool names, parameters, completion-result capture, and parent acceptance or
reopening semantics need a separate wire proposal.

## Waiting, wake-ups, and escalation

### Reply waits

At review time the service uses its own wait record and fresh observations, not
phrases parsed from the last assistant message:

| Recipient condition | Action |
| --- | --- |
| Correlated reply already exists | Resolve the wait and ensure its queued delivery; do not remind the recipient |
| Foreground work or an applicable request is queued/running | Leave that work intact; retain the wait and next review |
| Confirmed idle, unanswered request, no applicable recorded obstacle | Issue one correlated reminder to the recipient at its normal input boundary |
| Waiting on relevant native work or user action | Expose that reason to the waiter; preserve the event/review path |
| Waiting on the waiter, or repeatedly making no response | Expose the dependency facts to the author/owner or coordinator instead of alternating reminders indefinitely |
| State unknown, disconnected, or delivery uncertain | Reconcile or report uncertainty; never treat unknown as permission for duplicate native dispatch |

A reminder should name the original request and expected action: "A is waiting for
your response to M; answer it or record the obstacle." It grants no new authority,
does not cancel a running tool, and does not bypass permissions or user stops.

A report sent to the parent is not a correlated reply to a peer. The service must
not close a peer's wait merely because the recipient emitted a final message.
Any incoming message can still resume a waiting session under the existing
delivery contract; waiting for M does not mute a question N.

### Unfinished assignments and background work

An open assignment whose foreground execution ends without explicit completion,
blockage or a valid continuation path is eligible for a completion reminder. Apply
this only to admitted assignments, not every idle imported conversation.

Native background references can justify sleeping when they are relevant to the
assignment. A long-lived unrelated dev server must not disable all supervision.
Partial observations and unknown snapshots require conservative reconciliation;
existing background holds remain intact. If the adapter cannot identify the native
work, an explicit bounded wait/review is needed rather than invented completion.
Finishing background work must arrange a continuation when needed; it cannot rely
on an idle native harness resuming the model automatically.

### Bounds and mutual waiting

Reminders have a bounded budget per unresolved obligation generation. Initial
budgets and review intervals are open configuration decisions. After unsuccessful
reminders, persist and deliver an escalation rather than repeatedly spending model
turns. "Still waiting" alone does not reset the budget indefinitely.

Restarting a timer, re-registering the same unanswered request, or receiving an
unrelated message/ACK must not create an unlimited fresh budget. Exact budget
renewal requires an explicit policy and observable resolution or owner decision.
Each wait also needs an owner-visible overdue/escalation deadline. Reviews may
observe legitimately running work and defer a reminder, but cannot hide an aging
wait indefinitely. An overdue notice does not cancel the work or declare it failed.

For two reviewers, show facts: "A waits for B's reply to M; B waits for A's reply to
N." The author or coordinator can ask one to provide its current findings first.
The service schedules attention; it does not invent the review conclusion or claim
to resolve semantic deadlocks. An unavailable owner leaves a visible blocked
obligation; a root session exposes the issue to the user.

All stale timers and queued reminders recheck wait generation, reply presence,
execution state and availability immediately before dispatch. One reminder may
cover several eligible waits, but no unanswered obligation may disappear during
coalescing. A late reply remains visible if the wait was already escalated.

## Cancellation, restart, and recovery

Persist assignments, waits, generations, result references and pending
notifications independently of a host's bounded activity replay. Rebuild timers
from durable deadlines, then reconcile host executions and mailbox delivery claims.
UI epoch/revision changes do not reset a task's identity or reminder budget.

Reuse the existing uncertain-delivery rules: service acceptance, native dispatch
and model consumption are different facts. A crash after native handoff must not
cause blind prompt replay. Reconcile, deduplicate or expose uncertainty. Require
idempotent service transitions and stable notification identity, without claiming
exactly-once LLM execution.

Explicit cancellation closes or suspends the relevant continuation obligations
before a timer can restart them. Preserve existing semantics for accepted mailbox
messages: cancelling their sending call does not withdraw them. A late reply or
background completion can still be recorded and reported without reviving cancelled
work. Distinguish a user cancel from an unexpected interrupted turn; the latter
needs an exposed outcome and an authorized recovery decision, not an automatic
success or an unbounded retry.

Maintenance, permissions, unavailable native sessions, and authentication failures
remain existing execution constraints. Wake scheduling cannot clear them or alter
native configuration. Process retention and background unload/migration protection
continue to follow their own contracts; a sleeping model does not require keeping
every idle process alive forever if obligations can be recovered safely.
In particular, this proposal does not extend the existing bounded orphan-host
grace (10 minutes for busy orphan hosts in the discussion baseline). Its expiry
requires an honest interruption/recovery outcome, not a completion claim.

## Safety and liveness properties

These are properties to establish during implementation, not proofs supplied by
this discussion. Let `pending(w)` mean an unresolved registered wait and
`eligible(s)` mean that existing execution policy permits a new turn for session s.

**Safety:**

- Every admitted assignment has one stable identity and a service-verified owner.
- A turn end never implicitly changes an open assignment to completed.
- Resolving a wait requires its correlated event or an explicit recorded disposition.
- Unknown activity never becomes confirmed idle, empty, successful or answered.
- An ineligible session is never restarted by a watchdog.
- At most one native dispatch claim exists for the same wake intent/generation;
  a lost response is not proof that no dispatch occurred.
- A terminal assignment cannot be reopened by a stale event. Results and notices
  remain available under their explicit retention policy.
- Every eligible automatic report is delivered or has a visible pending/failure
  disposition; initiator-based relevance guesses do not discard it.

**Liveness and visibility, assuming a running service, fair event/timer processing
and usable persistence:**

- Each open obligation has executing work, a registered continuation with a next
  review, or a visible blocked/escalated disposition.
- `pending(w)` eventually leads to its correlated event being handled, eligible
  attention being scheduled, or an exposed blocker/escalation. It cannot remain
  an unexamined edge forever.
- A reply becoming available eventually reaches its waiter or produces a visible
  delivery outcome; observing a reply does not remove its pending delivery intent.
- Repeated nonprogress exhausts a bounded reminder budget and surfaces the issue.
- After restart, retained unresolved obligations regain the same continuation or
  escalation path rather than relying on a model to remember them.

These properties guarantee accounted-for progress or visible inability to progress.
They do not guarantee a correct answer, termination of an external build, a human
response, or successful completion of every assignment.

## Scenarios and acceptance criteria

Use deterministic reducer/scheduler tests with a controlled clock and delivery
barriers before expensive model runs. Runtime tests must exercise actual mailbox,
host and restart boundaries; reducer tests alone do not prove native recovery.

| Scenario | Required observation |
| --- | --- |
| Parent delegates; child ends a turn without an explicit outcome | Automatic report arrives; assignment stays open; a continuation check remains |
| Non-parent attempts delegation | Refused before delivery with an actionable error; ordinary peer messaging remains available |
| Two reviewers exchange questions after initial reports | Later eligible reports still reach the coordinator; initial final text did not close their assignments |
| Explicit wait for M; recipient goes idle unanswered | Recipient gets one correlated reminder; its resulting response reaches the waiter |
| Both reviewers await each other | Incoming questions still arrive; dependency facts become visible and bounded escalation prevents silent indefinite waiting |
| Reply commits while a deadline fires | One consistent resolution; stale wake is cancelled or harmless; reply is still delivered |
| Reply is only partial or addressed to a different message | Matching is by identity; no unrelated wait closes; further waiting is explicit |
| Parent/report final exists but peer reply is absent | Peer's reply wait remains unresolved |
| Related background build outlives the turn | Sleep is legitimate, native retention holds remain, and completion/review schedules the required continuation |
| Unrelated dev server or partial/unknown snapshot | No blanket exemption from supervision and no fabricated task completion or lost background hold |
| User intervenes or a future peer steer is accepted | Original obligations survive; acceptance is not fabricated consumption; unrelated task status is unchanged |
| Child explicitly completes, then later revises its review | Separate completion claim and immutable results; revised eligible report arrives without silently reopening the task |
| User cancels as a reminder is queued | No automatic retry; stale generation cannot revive the work |
| Parent is archived or a report cannot be delivered | Durable pending/visible failure policy is exercised rather than log-only loss |
| Conductor restarts before or after native handoff | Obligations recover; uncertain dispatch is not replayed blindly; no duplicate reminder storm |
| Repeated reminders receive no usable response | Budget exhausts; owner/user sees the unresolved obligation |
| Closed host route, native failure, or no final text | Honest interruption/failure report; assignment is never inferred completed |

## Implementation sequence and open decisions

The user approved six independently reviewable rollout iterations:

| Iteration | Deliverable | Acceptance boundary |
| --- | --- | --- |
| 1. Explicit delegation (**built**) | Managed `delegate_task`, immediate-parent validation, trusted envelope and durable correlation, including initial spawn | New/existing session instructions, rejected relationships, retained retry/restart, queued access checks and failed spawn persistence; existing messaging and reports preserved |
| 2. Reliable complete reports (**built**) | Immutable full result identity/retrieval, cause/outcome correlation and durable delivery or visible failure | Long results, revised reviews, restart during publication/delivery, unavailable or archived parent; broad automatic report eligibility preserved |
| 3. Observable reply waits (**built**) | Explicit response dependency on message M, persistence, resolution and diagnostics | Mutual waits remain visible and receive new input; restart restores edges; ordinary notifications acquire no reply obligation; no new automatic reminders yet |
| 4. Targeted reply reminders (**under review**) | Fresh activity checks, bounded recipient reminders and owner escalation | Reply/deadline races, cancellation, maintenance and uncertain handoff; enable first on an opted-in test group; disabling reminders preserves messaging and wait records |
| 5. Assignment outcomes and other waits (**5a participant API; user control pending**) | Explicit completed/blocked/cancelled outcomes and background/child/user-action continuations | Partial final text does not complete work; unrelated native work grants no blanket exemption; initially observe without the general completion watchdog |
| 6. General completion supervision | Detect an open admitted assignment left without execution, valid waiting or an exposed obstacle | Seven-agent team scenario, native background work, mutual waiting, user intervention and restart; only now enable completion reminders |

Each iteration must be usable and reviewable without deploying the next one. The
first two are standalone improvements. Preserve running hosts and native threads
across service updates; cached creation instructions require fresh tool and
per-message guidance rather than rewriting native configuration. Early steps can
ship on the service/MCP side; a dependency-graph GUI is a later presentation choice.

Specify exact tool/wire contracts and capability compatibility for each iteration
before implementing it. Use deterministic tests and scoped runtime checks, then
review the change independently. Enable scheduling only after its passive state
and cancellation/recovery behavior have been observed. Measure real team workflows
before considering coalescing or other noise policy.

Open decisions include exact tools/wire and capability negotiation; completion and
reply-expectation registration; assignment cardinality; review intervals and reminder
budgets; background-to-assignment evidence; retention and transactional storage;
archival/root-user escalation presentation; blocked/paused/failed distinctions;
late-result acceptance and explicit reopening; and any future managed-message
steering. None is settled by choosing a tool name in this document.

General cycle detection, automatic summary-based filtering, and rate limits are
not prerequisites. Any later noise reduction must preserve the no-silent-loss
properties and remain separately reviewable.

## References

- [Project design](design.md), [messaging](messaging.md),
  [child reports](service-protocol.md#reports), [session activity](session-activity.md),
  [steering](steering.md).
- [ACP v1 extensibility](https://agentclientprotocol.com/protocol/v1/extensibility).
- [Official MCP Tasks extension and schema status](https://github.com/modelcontextprotocol/ext-tasks/blob/main/README.md),
  [2026-07-28 task lifecycle](https://github.com/modelcontextprotocol/ext-tasks/blob/main/specification/2026-07-28/tasks.md).
- [OMP result routing at 6f03614](https://github.com/can1357/oh-my-pi/blob/6f03614d761366972e80e84e25d1418ed678d2c7/packages/coding-agent/src/task/executor.ts#L3697-L3789):
  useful provenance tracking, but peer-only suppression and reliance on explicit
  publication are not adopted as Gorynych's default reliability policy.
- [Codex completion routing at 05ae1b0f](https://github.com/openai/codex/blob/05ae1b0fdd5ab412d24248acc76c5d9f6f275440/codex-rs/core/src/agent/control/completion.rs#L33-L150):
  delivery/wake modes and parent result routing are separate concerns.
- [Claude Agent Teams](https://code.claude.com/docs/en/agent-teams) and
  [LangChain subagents](https://docs.langchain.com/oss/python/langchain/multi-agent/subagents):
  comparisons, not evidence of Gorynych runtime guarantees.

The earlier deferred note in local commit `f37c50a` proposed initiator-based report
exclusions. The decisions above supersede those exclusions; the note was not
integrated into `main`. No runtime capability is introduced by this documentation.

### Passive reply and child continuations (5b first slice)

A managed assignee may use `update_continuation` with an assignment source, ID, exact generation, expected revision, operation ID and `register`, plus either their retained reply-wait message ID or the source, ID and exact generation of an immediate child assignment for which they are the parent. `withdraw` removes the continuation. Parent and assignee can read it; it does not change the owner's outcome or start a turn. Terminal owner outcomes retire the continuation without changing the dependency.

Reply references bind the wait's message ID, waiter and immutable admission sequence. Read reconciliation reports `waiting`, `ready`, `cancelled`, `undeliverable`, `unknown` or `unavailable`, with separate `requestDelivery` and `replyDelivery`. `ready` means that the reply was accepted, not delivered to a native agent or read by one. Child continuations report `waiting`, `blocked`, `ready` after a terminal child outcome, or `unavailable`; they expose a generic blocker rather than the child's private summary. A terminal child does not complete its owner.

Same-store admission validates the reference under the owner's publication lock. Cross-store admission binds a trusted target snapshot without nesting store locks; a dependency may disappear between observation and publication. On each read the original identity is checked again, and a missing or replaced dependency is `unavailable`, never the state of a replacement. Retained operation retries do not require the target to remain present. No timers, wakeups, native background, user-action targets or changes to report delivery are part of this slice.

A child continuation also exposes the exact independent assignment `delivery`. For an open child, `failed`, `not_started` or `suppressed` yields `undeliverable`, while `uncertain` yields `unknown`; terminal outcomes remain `ready` and blocked outcomes remain `blocked`. These dispositions neither change the owner outcome nor start or repeat a turn.

A managed assignee can discover its own observed headless Claude tasks through `list_background_tasks` and register one with `update_continuation` using `background_ref`. Each listed task includes a bounded `reference` selector; pass it as `background_ref`. The first registration requires that selector to match the calling assignee and the exact current trusted host, process stream, task ID and observation revision. If the observation changes, list again. The selector is not an authority credential. The service persists the verified evidence and a bounded selector fingerprint for idempotent retries. A newer complete observation on the same host and stream that omits that task yields `ready` to inspect; it does not prove success. If the host or route is unavailable, evidence is partial or unknown, or the stream is replaced, the view is `unknown`. Retrying an already accepted operation remains idempotent if its evidence is later unavailable. Registration, withdrawal and owner cancellation do not stop or wake the native task.

### Passive assignment diagnostics (step 6 first slice)

Participant-scoped assignment reads and lists include a bounded, computed `diagnostic`. This is observation only; it never schedules or grants authority. `reasonCode` distinguishes explicit terminal and blocked outcomes, queued or unconfirmed assignment handoff, confirmed delivery failure, dependency queue/handoff/failure/unknown, valid reply/child/background waiting, reply delivery disposition, and `ready_to_inspect`. The existing outcome, delivery and continuation fields remain independent and authoritative for their respective facts.

`execution` is always `unknown` in this slice. An aggregate session activity is exposed separately with `session_only` scope and unverified freshness: another assignment, user turn or background task does not prove this assignment is executing. An idle default is returned as unknown, not confirmed idle. For a hosted delegation with delivered input, an exact observed initial terminal and confirmed loaded foreground idle on the same route, an open assignment with no recorded continuation reports `open_without_recorded_continuation`. The observation leaves the assignment open and grants no wake authority. Other paths without that proof remain `no_correlated_execution`. Existing continuation and explicit outcome states take priority.

For a hosted explicit delegation, `diagnostic.initialTurn` can be `terminal_observed` after its exact generated prompt receives an ordinary `end_turn` response, delivery is durably recorded, and its terminal is journaled on the same uninterrupted host route. This in-memory, one-per-session observation is independent of report capture and is lost on service restart, route removal/replacement, or a later observed assignment. All other paths return `unknown`; it does not establish current execution, idle, success of the assignment, or absence of a continuation.

`diagnostic.foregroundIdle` is a separate, ephemeral observation. For the exact currently retained hosted delegation terminal, `loaded_idle_observed` requires a live Codex observation for a loaded thread on the same uninterrupted host route. A later `IdleThreadStatus` or a [negotiated early-idle confirmation](service-protocol.md#passive-assignment-diagnostics) can supply this observation. Both paths require no subsequent prompt, native activity or permission request and no currently pending foreground work. Replay, history, generic idle, not-loaded, errors, closed or replaced routes and other adapters cannot establish it. A new activity invalidates the correlation even if another idle arrives later. Otherwise the observation is `unknown`.

The exact response arrival samples an in-memory activity fence synchronously before the RPC response task completes. Activity or permission intervention before terminal publication invalidates later idle correlation even if it has already ended; the independently observed terminal can still be retained. Codex notLoaded, thread/closed, systemError and unknown lifecycle status revoke this correlation for the old terminal, including during history import. A later idle on the same connection cannot restore it; a new exact terminal is needed.


### Completion reminder storage checkpoint

The service contains an internal, bounded mailbox storage primitive for a future manual
completion reminder. It is not a user-facing control, does not authorize dispatch, and
does not schedule or send input. Its final handoff record is separate from the assignment
outcome and the original delivery. A claim checks the delegation identity and generation,
revision, open status, delivered input and absence of a continuation in the mailbox COW
transaction. A prior claim for that generation consumes the attempt even after settlement.
A started record projects as uncertain after reopening; a disconnect alone cannot prove
that input was not sent.

The storage reserves bounded space for a possible owner notice before acquiring a claim.
Unresolved attempts hold their assignment rows; a trusted exact settlement or explicit
unknown closure releases that hold. An unacknowledged unknown notice survives ordinary
assignment eviction and is not silently evicted. The notice records that delivery was
unknown at closure; later definitive evidence does not rewrite the notice. Full capacity
defers new attempts rather than blocking ordinary messages or assignments. Owner-scoped receipt methods use the existing peer-token boundary: the service derives
the owner session from the token, rather than a client-supplied actor. The ACP
`_gorynych/list_completion_notices` and `_gorynych/ack_completion_notice` methods, and
their managed MCP counterparts, expose only that owner’s notices. ACK is idempotent
while its receipt is retained and never changes the assignment outcome.

This checkpoint does not provide a production host ledger, adapter acknowledgement,
policy ordering, trusted user control, or a manual trigger. The claim requires an exact immutable binding; a legacy unbound record cannot support
recovery by inventing a current host. A future production caller must also enforce the
operator opt-in, owner-token authority and full dispatch and recovery checks before this
storage can be used to send input.

The planned authority boundary separates operator configuration from a manual owner
request. A future launch-time opt-in must select one exact project and group instance;
there is no runtime RPC that enables it. The request and owner notice acknowledgements
must resolve the session from its peer token and verify it against the durable assignment
owner. This is service-level session identity, not proof of a human or OS isolation from
other processes of the same user. The shared ACP pipe, client metadata and an absent token
do not establish user authority.

The UI metadata store can allocate an internal durable group instance token. Renaming
the group preserves it; deleting the group removes it atomically, so recreation of the
same public key gets another token. The future configuration must retain and compare
the originally approved token, including across restart, and must not silently bind a
replacement group. Allocation of this token does not grant opt-in or send anything.

The in-progress completion handoff storage uses a durable mailbox stream incarnation
and monotonic claim number. A bounded host ledger retains a watermark while compacting
only a proven pre-commit abort or an exact released receipt after durable consumer
settlement. A missing row below that watermark is stale/unknown, not proof of no input.
The ledger has a separate incarnation anchor; initial creation requires a durable
mailbox stream with no prior claims. These primitives are not wired into dispatch or
recovery yet. They do not promise safety if a person manually rolls the canonical data
directory back to an older backup.

If initialization was interrupted after writing the ledger anchor, a missing ledger can
be repaired only when the exact mailbox stream is still durably pristine. A previously
used or mismatched stream remains unknown. After independently proving exit of the
exact original producer, an admitted row may be compacted only after the matching
mailbox transaction durably records `unknown_closed` and its owner notice. This is
independent of adapter ACK and never establishes that input was absent. These internal
operations still require the production authenticated host/adapter integration.

A hosted headless Claude adapter and its authenticated current AdapterHost connection can
negotiate a private guarded handoff and prompt-observation capability. The host accepts
a submit only for an already published exact mailbox-derived ledger row and matching
current host, session, prompt, stream, sequence and digest. The durable `BeginForward`
marker is committed immediately before the adapter writer; missing or stale admission
is not a no-input proof. Adapter receipt revisions and ACK are retained by the host
before consumer settlement. External ACP requests and notifications cannot invoke
these private methods. The current driver is internal; the owner trigger, policy fence,
and automatic recovery integration are not yet connected.


## Coordinator inbox checkpoint

For newly correlated lifecycle delegations, terminal outcome summaries and correlated replies can share a bounded FIFO mailbox handoff. The service claims the exact batch durably before sending one normal prompt; an interrupted or lost handoff is uncertain and is not replayed. The assignment outcome and notice delivery are independent. Blocked work remains visible through assignment reads. A started notice and a later outcome retain separate sequence identities. Full Access recipients must read the summary through the existing assignment tool.

An acknowledged, exactly correlated full turn report remains available through the existing bounded report history without a second report wake. The assignment view and notice include its reference only while the matching report remains retained. When automatic completion supervision is unavailable at initial turn completion, an open delegation without a continuation gets a factual fallback notice if report delivery is enabled. An explicit `report:false` opts out of that implicit initial-turn notice, including after later route loss; recorded outcomes and a settled guarded reminder still have their own notice paths. A successfully ended guarded reminder can create one factual escalation if the assignment is still open without a continuation; an uncertain reminder never proves completion. An exact producer-loss closure is reported as unavailable, not as a successful reminder. Archive restore requeues pending mailbox work.

A producer-acknowledged report records its report reference but does not establish the exact successful prompt boundary, route, or epoch. If that boundary remains unavailable after restart, or an acknowledged report records a failed, cancelled, or stopped turn, one factual report-only notice makes the open assignment visible without claiming that a reminder ran. The existing automatic supervisor and fallback publish under the same mailbox lock: whichever is committed first excludes the other. Once a fallback is issued, automatic dispatch for that generation stays disabled; a separately requested manual reminder is still permitted and does not create a second escalation for the same episode.

A lifecycle delegation entering `blocked` queues one owner notice with its reason under the same access and Full Access rules as outcome notices. Repeating `blocked` does not queue another notice; reopening removes a notice that has not started, while a started or uncertain handoff is never replayed. A later transition from `open` to `blocked` creates a new notice. The assignment remains nonterminal. A retained exact report is linked when available.

A single correlated reply may resume a lifecycle delegation only when its retained wait ID, wait sequence, sender, recipient and exact reply sequence identify one assignment generation. The same identities are rechecked at the atomic mailbox handoff, and the report remains a `reply` report. If that assignment records a completed or failed outcome, or a new blocked notice after the durable claim of that exact reply, the acknowledged full reply-turn report is retained and linked without a second report wake. A blocker already recorded before that claim does not suppress the report. A batch containing multiple items, a wait shared by multiple assignments, missing or stale provenance, or an assignment without a matching outcome or notice keeps ordinary report delivery. Child-outcome continuations are not correlated by this rule.

An exact initial turn is recorded durably. On restart and on the existing automatic-supervision sweep, the service rechecks open assignments without continuations or reminder claims; if the current scope or supported route is unavailable, it queues one factual fallback. A route that has not reattached at restart is unavailable at that observation point. The fallback describes supervision availability, not whether a reminder was sent, and does not submit one. Reminder recovery and notification handoff remain separate durable operations; a lost notification response remains uncertain. An unknown-closure notice remains the sole escalation even if exact terminal evidence arrives later. The inbox does not infer an assignment outcome from prose or wake a session by steering.


## Peer-turn results

Peer-turn replies are on by default; `--no-peer-turn-replies` disables them and the legacy `--peer-turn-replies` remains accepted. This enables new sender-addressed captures for ordinary direct `send_message` turns on negotiated hosted headless Claude and Codex routes, including outside senders. The service must have supplied the managed `gorynych` MCP server for the exact live session and connection. A client-supplied `gorynych`, `--no-peers`, an unknown server form, an unsupported adapter or host, and a session without a proven live binding use the existing delivery path. The binding is not reconstructed from a surviving host and is cleared on load or resume; those sessions remain on the existing path until a fresh proven binding is available. A client-supplied stdio `gorynych` is not replaced to establish this feature.

The source message ID, mailbox admission sequence, sender, recipient and prompt ID bind a capture to its triggering turn. On a successful terminal, the final answer goes to that sender regardless of its relationship to the recipient. An automatic answer does not itself start another automatic-answer chain. An empty successful turn creates no empty message. Long results use the bounded report preview, indicate truncation and give a `read_report` reference.

An explicit `reply_message` suppresses the automatic answer only when native evidence identifies that exact call in the originating turn and the mailbox confirms the accepted reply ID, participants, triggering message and later sequence under the settlement lock. Acceptance and delivery are separate: a later delivery failure follows the ordinary failure-notice path. A reply to another message or an ordinary `send_message` does not suppress this turn's answer. A versioned proof from the managed tool's validation of empty reply text, before request creation or dispatch, leaves the automatic answer eligible when the matching native call carries that exact proof. Generic tool errors, lost or malformed proof, timeout and transport failure do not establish refusal.

Outside senders can use `read_report` with their mailbox identity to read their own retained peer capture. Kimi and DSH ACP updates have not been shown to carry a complete, correlated accepted MCP receipt for this purpose; Claude TUI hook updates likewise have not established the complete turn-bound proof. These routes stay on the old path until that evidence is established.

The full captured report remains subject to bounded retention. The exact sender and recipient can read its peer capture; parent history remains governed independently by the existing parent and `report:false` policy. A distinct parent is not woken merely because a turn initiated by another peer ended. An explicit message to that parent retains its own ordinary delivery semantics. A peer result does not change an assignment outcome.

The host durably publishes terminal evidence with the capture. A confirmed terminal with absent or incomplete peer evidence, an unconfirmable witnessed reply, or an incomplete capture settles as `outcome_unknown`, without an automatic message or parent wake. A host-reported capture failure and recovery after proven exit of the exact original producer also retain an unknown disposition; available report content and known terminal facts remain separate. A live or unverifiable producer and a missing receipt remain unresolved; retryable mailbox pressure defers settlement without authorizing another handoff. Failed, cancelled and stopped terminal facts are retained separately from successful-answer suppression.

Settlement and any outbound message share a mailbox COW commit. The exact source and report remain pinned until the report is durably retained and the matching mailbox/report acknowledgement completes. Recovery uses the saved identity and mailbox incarnation, including after restart without the launch option; an interrupted or uncertain native handoff is not replayed. Disabling the option stops new peer admissions and does not discard in-flight recovery.

Windows tests exercise the ordinary service executable, its separate AdapterHost, FakeClaude and the managed MCP server, including an accepted explicit reply, an automatic result, fallback and uncertain recovery. An isolated Windows smoke with Claude Code 2.1.302 also confirmed that an accepted reply suppresses the automatic result and that the versioned pre-accept refusal is preserved in native output and yields one automatic result.
