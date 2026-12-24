# Ideal architecture for Gorynych

**Discussion draft for [#207](https://github.com/Phoenix-/gorynych/issues/207) · 24 December 2026.**
Baseline `54119c4`. This is a target design. The [current design](design.md)
and [service protocol](service-protocol.md) describe what ships today.

> When Gorynych can transparently pass an obligation to the next participant
> in the protocol, it should avoid implementing that obligation a second time.

A useful test is to ask who can answer a retry after everyone else restarts.
That participant needs enough evidence to answer it. A component that merely
observed the operation may be able to forget it as soon as it disconnects.

## Two ways to say “run the tests”

**A user sends a prompt.** The client submits “run the tests” with key K to
session S. The conductor forwards K unchanged. The agent inserts the input
and returns message ID M. The conductor relays M. If the connection breaks
after insertion, another attempt with (S, K) reaches the same authority and
returns M without a second insertion. The conductor can forget the exchange
once it has passed on the result, provided it has made no separate promise.

**Another agent sends mail.** A sender asks Gorynych to deliver “run the
tests” to S. The recipient may be busy, offline or on hold. Once Gorynych
acknowledges the mail, the sender can leave. Gorynych must still know what
it owes, to whom and on whose authority. It saves the letter and delivery
state before acknowledging it. Later it submits the input to the agent.
Here Gorynych is the client of the receiving agent and owns the submission
key. It can change delivery strategy without creating another letter.

The same text can be submitted twice deliberately. Text, timestamps and
adjacent journal positions cannot identify a retry in either example.

## Who owns what?

```mermaid
flowchart LR
    ACP[ACP client] <--> B[Bridge]
    B <--> C[Conductor]
    AHP[AHP client] <--> F[AHP face]
    F <--> C
    C <--> H[Adapter host]
    H <--> A[Adapter]
    A <--> N[Native harness]
    C <--> S[(Service state and mailbox)]
    C <--> J[(Transcript cache)]
    A -. when needed .-> R[(Adapter receipts)]
```

Arrows show communication, not a transaction boundary. The AHP face can
remain an in-process client. A native ACP agent can occupy the adapter and
harness roles together. Multiple clients can observe a session. They must
agree on the identity of the agent that accepts input for it.

| Owner | Responsibility | Lifetime |
|---|---|---|
| Client | User intent, original request, key for each submission | Until the outcome is resolved or the user abandons the request |
| Bridge | Buffer unsent input and reconnect a live client | Connection recovery window, unless it promises durable queuing |
| Conductor | Route sessions, coordinate writers, enforce policy, order observations and attach observers | Live coordination, plus any durable routing or policy decisions it makes |
| Adapter host | Keep running work and pending interactions reachable while the conductor restarts | Host incarnation and bounded replay window |
| Adapter | Translate native semantics and supply missing agent guarantees | As long as each emulated guarantee requires |
| Harness | Execute work and retain native conversation and attributes according to its contract | Native session lifetime and retention policy |
| Gorynych as a product | Mail, holds, assignments, reports, parent-child relationships and user-owned settings | Across restarts, until settlement, deletion or the applicable retention limit |
| Client face | Project shared facts into the negotiated protocol, reconcile client actions and manage replay windows | Usually a connection or service incarnation. Keep mappings needed by outstanding obligations longer |

Ownership is logical. An adapter may use a shared SQLite implementation for
receipts. Moving a session to a new host must preserve access to those
receipts. A second database per adapter process would defeat that goal.

## What transparent forwarding requires

The reference is the pinned [ACP v2 beta.5 prompt lifecycle](https://github.com/agentclientprotocol/agent-client-protocol/blob/schema-v2.0.0-beta.5/docs/protocol/v2/prompt-lifecycle.mdx#retrying-a-prompt).
The [idempotency RFD](https://agentclientprotocol.com/rfds/v2/idempotency-keys)
explains the intermediary case. Our [output audit](session-event-sufficiency.md)
also covers beta.9. No new wire fields are proposed here.

1. Preserve the session scope, key, prompt semantics and destination on retry.
   A transport request ID identifies one attempt. A submission key identifies
   the logical request. A message ID identifies the inserted message.
2. Return the agent's insertion result. If the conductor reports success
   before downstream acceptance, it has accepted an obligation of its own.
   It needs durable custody or a weaker, explicitly negotiated acknowledgement.
3. The accepting agent must recognize a recorded key while it retains the
   inserted message, including across reconnects and restarts. A local
   transcript eviction cannot shorten that lifetime. Preserve the original
   message ID, or maintain a stable mapping wherever translation is unavoidable.
4. A repeated acceptance must not duplicate local side effects either. Reuse
   the existing message in the transcript. Do not start a second execution,
   send another notification of delivery or create another assignment.
5. Without an end-to-end guarantee, distinguish confirmed acceptance, proven
   non-insertion and unknown outcome. A timeout, missing replay row or dead
   connection can leave the outcome unknown. Avoid automatic resubmission
   when a duplicate could matter. Do not turn uncertainty into a definitive
   rejection that invites an unsafe retry.

If the harness lacks this support, the adapter is the closest component that
can reconcile native IDs, pending work and history. A receipt written before
dispatch can fence a retry. By itself it cannot tell whether the harness
acted before a crash. If the adapter cannot recover that answer, keep the
limitation visible. The same applies when a session moves to another backend
that cannot recognize the original key.

**Today** [ClientConnection](../src/Gorynych.Service/ClientConnection.cs)
extracts the key and removes it from the forwarded prompt.
[Conductor.PromptV2Async](../src/Gorynych.Service/Conductor.cs) owns the
[receipt](../src/Gorynych.Service/SessionJournal.PromptReceipts.cs) and
allocates a service message ID. Keep that responsibility until a replacement
has proved the same guarantees. Existing keys must still resolve at their
original authority during migration.

## Steer is a delivery choice

In ACP v2 the client can send `session/prompt` during active work. The agent
decides when to insert it. The [v1 steering extension](steering.md) has a
more specific contract. A request to inject into this execution only must
not silently become permission to start another turn.

Most of a steering attempt can live in memory. A successful insertion,
model consumption and completion of the work are three different facts.
A service promise may depend on one of them long after the attempt ends.

For example, [mail delivery](messaging.md) can combine several letters into
one harness input. Keep the ordered letter IDs, recipient, actual submission
identity and outcome until settlement. Bind a steer to the execution it
joined, even when it carries its own prompt ID. If the read policy needs
evidence of a later agent step, retain that evidence or a settled decision
outside evictable history. An ambiguous interval stays unknown. Rebuilding
a client view must never trigger delivery.

## Restart one component at a time

For a planned conductor update with a surviving bridge and adapter host:

1. Stop admitting new work to the retiring conductor. The bridge holds
   unsent requests with their original identities and applies backpressure.
2. Finish short handoffs where possible. Record which operations remain
   with a live owner. Bound the wait and handle cancellation explicitly.
3. Leave active executions with the host. It buffers ordered updates and
   acceptance evidence while the conductor is absent.
4. Reattach to the right host generation. Reconcile current state, replay
   the missing interval and join the live stream without a gap. If the
   buffer overflowed, request a fresh snapshot or report incomplete coverage.
5. Release unsent requests in session order. Resolve uncertain attempts
   through their owners before deciding whether to resend them.

A drain reduces ambiguity. It cannot guarantee that the last response
reached the caller. The [hosted restart](service-protocol.md#adapter-hosts)
already keeps running turns alive. The sequence above is the target for
all handoffs, including short ones.

| Failure | What a client should expect |
|---|---|
| Planned restart of one component | Continuity while the adjacent owners and buffers survive |
| Unexpected loss of a bridge, conductor or host | Reconcile with surviving owners. A lost host may end work. Never infer success from idle or disconnect |
| Full machine restart | Recover durable commitments and available native history. Report unresolved attempts honestly. Do not replay actions to recreate runtime |

[AHP reconnect](https://github.com/microsoft/agent-host-protocol/blob/spec/v1.0.0/docs/specification/lifecycle.md#reconnection)
recovers a view through action replay or snapshots. The [current face](ahp-face.md)
can require fresh initialization after service restart. A client sequence
number alone does not establish whether an agent accepted a prompt.

## A transcript cache we can afford to lose

**Target invariant:** evicting the entire cache may make opening a session
slower or expose an explicitly incomplete history. It must not lose a
service commitment, repeat a side effect, fabricate a successful outcome
or silently skip new input on reconnect.

This is conditional on what each harness can reproduce. An adapter that
can resume execution may be unable to return a transcript. If Gorynych
promises history beyond native retention, it owns an archive for that
promise. Decide this explicitly for each class of data.

| Data | Proposed treatment | When can it go? |
|---|---|---|
| Reconstructible messages, tools and attachments | Bounded local cache | When the source can supply the promised view again |
| Partial chunks, pending approvals, live terminals | Ask the live owner on attach | When the interaction ends or the owner is gone, subject to any audit promise |
| Replay positions, native marks, search indexes | Bind to a cache generation and source | Invalidate together on eviction or incompatible rewrite |
| Native patch bases and terminal deltas | Keep a reconstructible base at each retained boundary | After rebasing the surviving suffix or invalidating it |
| Delivery evidence and accepted work awaiting handoff | Store with the owner of the outstanding promise | After settlement and any required retry window |
| Service-only history, causal links and authorship | Keep the minimum needed for promised history or durable relationships | According to that promise, independently of native transcript trimming |

The live event stream can be richer than the cache. Preserve native patches
and legacy replacement snapshots as distinct inputs. Missing fields, explicit
nulls, block order and unknown fields can affect future projections. Preserve
known links between executions, inputs, tools and children at the point where
they are observable. A client-visible turn may group several inputs, and a
mail delivery may require different views for sender and recipient.

The [session events RFC](session-events.md) describes the facts a projection
may need. The [sufficiency matrix](session-event-sufficiency.md) asks whether
we can reproduce each view. This draft adds a separate question for each
fact: **who must be able to reproduce it, and for how long?** The journal
owns the ordering of its retained observations. Observing a fact does not
automatically give the journal permanent responsibility for it.

**Today the journal is unsafe to discard.** The primary JSONL supplies
replay and evidence for recovery. A native mark can outlive a missing file,
a stored host cursor can suppress retransmission, and a client can present a
position from an older history. Receipts also live beside the journal.
[HistoryCatchUp](../src/Gorynych.Service/HistoryCatchUp.cs) can recover
some facts only when the old rows still exist. The [diagnostic shadow](journal-replay.md)
can diverge under retention and is never a failover copy.

## What to prove before changing storage

1. **Inventory obligations.** For each fact, name its owner, the concrete
   promise that would break on loss, the evidence available elsewhere and
   the earliest safe deletion point. If no promise breaks, try keeping it
   only in memory. Start with keyed prompts, mail and child relationships.
2. **Test both sides of acceptance.** Interrupt before dispatch, after
   insertion but before the reply, and after the reply but before local
   publication. Repeat with a host change, a duplicate key, two deliberate
   identical prompts and an unkeyed request. Check the native execution count
   as well as what each client sees.
3. **Run a cold rebuild on disposable copies.** Capture a reference view and
   outstanding obligations. Isolate the cache from receipts, invalidate its
   cursors and native mark, then ask the adapter for history from the start.
   Compare identities, content, gaps and unresolved work across ACP v2 and
   AHP. Exercise an adapter without history and a trimmed long conversation.
   Verify that opening, searching and scrolling cause no external action.
4. **Choose the smallest migration.** Keep the current mixed reader and
   receipts until the experiments justify removing a dependency. If new
   semantics require an incompatible record version, ship the reader first
   and test rollback against it. Database layout follows the ownership audit.

The paired writer experiment compares two encodings of the same input.
It cannot reveal what disappeared before that input reached either writer.
The cold rebuild experiment is the missing comparison.

## Open decisions

- Which parts of a conversation should remain available when the harness
  deletes or rewrites its own history? Should search cover more than the
  source can still return?
- Which adapters can honor keyed retries across host changes? How will
  previously issued service receipts remain reachable during a transition?
- When delivery is uncertain, which promises require further reconciliation
  and which can end with an explicit unknown outcome?
