# Ideal architecture for Gorynych

**Discussion draft for [#207](https://github.com/Phoenix-/gorynych/issues/207) · 24 December 2026.**
Baseline `54119c4`. This is a target design. The [current design](design.md)
and [service protocol](service-protocol.md) describe what ships today.

> When Gorynych can transparently pass an obligation to the next participant
> in the protocol, it should avoid implementing that obligation a second time.

A useful test is to ask who can answer a retry after everyone else restarts.
That participant needs enough evidence to answer it. A component that merely
observed the operation may be able to forget it as soon as it disconnects.

## Target for the transport core

The transport core owns no durable state and assigns no public message
identities. It routes requests, correlates in-flight work and relays the
insertion authority's answer. A fresh core can reconnect using the state
of the participants. A local cache can accelerate this, but discarding it
must never change the answer to a retry or the identity of a retained
message. A component that accepts work before forwarding it has taken on
an additional role and must own the consequences of that acceptance.

The inter-agent bus is a reliable client of this transport. It keeps its
outbox, delivery keys and outstanding obligations. The receiving agent
owns insertion and its retained transcript. A single process or database
can serve several roles without transferring these duties to the core.

Before adding a persistent field, identify the promise that would break
without it, its owner and the point at which the owner can forget it.
Prefer removing a dependency on a second transcript over building a
universal history store. Product archives, service-only facts and
coordination records belong to the features that need them.

This is a migration criterion. The current service still accepts some
inputs locally. Keep its receipts, bindings and journal evidence until a
replacement passes cold retry, cancellation and client handover tests.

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

## Two responsibilities in one service

**Session Runtime should work with Agent Coordination and its database
removed.** A user should still be able to discover, open, use and resume a
native session to the extent its harness supports those operations.

**Agent Coordination is a client of Session Runtime.** It accepts mail,
maintains relationships and tracks assignments and reports. MCP is one way
for agents to invoke it. A UI or a scheduler can use the same operations.
Changing the caller does not change who owes delivery.

```mermaid
flowchart LR
    ACP[ACP client] <--> B[Bridge]
    subgraph Service[Gorynych.Service]
        F[AHP face]
        P[Peer tools] --> Q[Agent Coordination]
        Q <--> S[(Mailbox, assignments and links)]
        Q -->|open, submit, observe| C[Session Runtime]
        B <--> C
        F <--> C
        C <--> J[(Disposable transcript cache)]
    end
    AHP[AHP client] <--> F
    M[MCP client in a harness] <--> P
    C <--> H[Adapter host]
    H <--> A[Adapter]
    A <--> N[Native harness]
    A -. when needed .-> R[(Adapter receipts)]
```

The two roles share a process and can share storage infrastructure. The
diagram shows the target dependency direction. No additional daemon, RPC
protocol or database is required. The same harness can act as an MCP
client and receive input through its adapter. The bridge and AHP face are other
clients of the same runtime.

### What crosses the boundary

The runtime discovers sessions, starts and reconnects hosts, coordinates
writers, fans out updates and unloads idle sessions. Its internal interface
should let a caller resolve a session, open or attach, observe ordered
updates, submit input with explicit delivery constraints, cancel work and
detach. It reports capabilities, current state, insertion results and
coverage gaps. A caller must have authority to act on the target session.

Coordination uses those operations and subscribes to observations. It
decides whether to queue a letter, honor a hold, request injection into a
specific execution or start a turn. It owns retry and settlement of the
letter. Runtime code should be able to perform the same submission without
looking up a mailbox row, assignment or report. A product policy that
restricts every caller must be enforced at admission, even for direct ACP
clients. Pass the decision or a policy interface across the boundary
without teaching the runtime the product's database schema.

An adapter owns problems specific to its harness. For example, it may need
a working directory to reopen a session, a mapping between native and ACP
message IDs, or a way to distinguish a live echo from a second insertion.
Promote a behavior into the runtime only when it has a common contract.

### Keep the core independent of individual adapters

The core may depend on a public capability and its semantics. It must
not consult the adapter name to decide how to reconstruct a message,
interpret a native file, repair a fork or recognize an echo. Test this by
substituting any implementation of the same contract. An adapter may
keep private data, including aliases needed to present that contract.
A shared database can host separately owned namespaces. The adapter owns
their meaning, migrations and retention. No service code joins those
tables. A remote adapter can keep them elsewhere. See
[adapter-owned persistence](history-overlay.md#adapter-owned-persistence).

### Identity when another client takes over

Classify an ID by the last consumer that may refer to it. A disconnect
ends a transport exchange. Another client can still see the same conversation.

| Scope | What survives a change of client |
| --- | --- |
| JSON-RPC request and local dispatch attempt | No public replay identity. Keep any unsettled operation evidence for its own lifetime. |
| Internal prompt or execution correlation | Runtime can discard it once no work, reference or recovery obligation needs it. Steering can join the same execution. |
| ACP v2 user message | The prompt result and live echo agree. When retained and replayed in the same session, its ID stays the same, including for a new client. Key by session, entity type and ID. |
| ACP v2 idempotency key | A separate client-supplied retry identity. Recognize it while retaining the message, across reconnects and restarts. For live-only messages the active connection rule applies. |
| AHP turn and pending input | Keep the IDs used by the shared chat state and its references. A pending ID can be linked to a turn through queuedMessageId. A new snapshot is not a request to resubmit. |
| Coordination letter, assignment and delivery attempt | Owned by the bus through settlement and any promised deduplication window. A batch can share one harness input. |

See the [ACP v2 prompt lifecycle](https://agentclientprotocol.com/protocol/v2/prompt-lifecycle),
[AHP chat channel](https://microsoft.github.io/agent-host-protocol/specification/chat-channel.html)
and [AHP reconnect](https://microsoft.github.io/agent-host-protocol/specification/lifecycle).
The comparison uses published ACP v2 beta.9 and AHP 1.1 semantics.
The repository's [ACP pins](acp-types.md) and [AHP negotiation](ahp-face.md)
are unchanged. A private insert-only extension does not inherit the
retry contract of session/prompt by implication.

### The recipient confirms insertion

For a forwarded ACP v2 prompt, the adapter is the insertion authority.
The transport may receive and buffer a request. Keep the request pending
until the adapter reports insertion in the conversation. Relay its public
message ID. The adapter interprets the harness evidence, such as a
correlated user echo or an insertion event. A queued command, an allocated
ID, a successful write to the host and a running turn are insufficient.
Local commands handled by the adapter can have a live-only insertion.

* Before dispatch, cancellation prevents forwarding. Return cancellation
  without adding a user message to history or to other clients' views.
* Once dispatched, relay cancellation to the owner. Do not decide the
  outcome from the local cancellation clock. If insertion won, preserve
  success even when the work subsequently stops.
* The adapter may emit the user message before or after its response.
  Forward that entity once, preserving its position. Do not create a
  second echo from the request or synthesize success from unrelated work.
* If the response is lost, the outcome can be unknown. Reconcile using
  the same authority and recognized retry key where supported. Never
  start a fresh submission merely to reconstruct the view.

The bus can independently confirm that it took responsibility for a
letter. That receipt says nothing about insertion at the destination.
Likewise an insert-only extension reporting injection into a queue must
not be upgraded to an ACP prompt insertion acknowledgement.

**Migration.** The current service can acknowledge an unkeyed prompt on
journal append and then cancel before dispatch. Preserve those existing
visible inputs and keyed receipts. Sharing a service-issued ID with the
adapter helps existing records but does not fix premature acceptance.
Test the new boundary first for forwarded unkeyed prompts with a second
client, early echoes, cancellation on either side of insertion, a lost
response and cold replay. Keep the old path isolated until verified.

### A stable address before a durable catalog

Start with the machine, the harness namespace and the native
session ID. Test whether that address resolves to the same conversation
after restart without a saved runtime catalog. A live host ID, process ID
or connection is never sufficient. If the harness needs an extra locator,
its adapter owns it. If Gorynych promises a stable alias across moves or
backend changes, the product owns the alias and its history. When resolution
is ambiguous, leave delivery pending rather than guessing a destination.

Consider a letter from Claude to Codex. Coordination can keep a link from
the letter to the recipient address and the accepted native message ID,
plus the sender's view and assignment when applicable. After a cache miss,
a projection can join the native message to that link and show its origin.
For a batch, several letters can point to the same insertion. The native
conversation stays readable even when the join is unavailable. Never infer
authorship from matching text.

Decide separately how long to keep a body and how long to show attribution.
If attribution must outlive the body, retain only the necessary link under
the applicable deletion policy. A link by itself cannot recover missing
message content.

### Could coordination run outside Gorynych?

The existing [outside MCP server](external-clients.md#agents-outside-gorynych)
illustrates the asymmetry. An outside agent can call `send_message` and
Gorynych can open a managed recipient. For the reverse direction, the
outside agent calls `receive_messages`, optionally with a long poll. When
there is no pending call, a queued reply alone cannot make that agent act.

Three capabilities matter independently:

| Capability | What it establishes | What remains to be done |
|---|---|---|
| An MCP tool accepts a letter | Coordination has taken custody | Reach the addressed session |
| An MCP client receives an event | Its event handler can react | Locate or wake the session and submit the input |
| An agent confirms insertion | The conversation accepted the input | Resolve consumption or task completion if promised |

As of 24 December 2026, [SEP-3415](https://github.com/modelcontextprotocol/modelcontextprotocol/blob/main/seps/3415-events-extension.md)
is Final and the official [MCP Events extension](https://github.com/modelcontextprotocol/modelcontextprotocol/blob/main/docs/extensions/events/overview.mdx)
is Beta. It describes polling, a live event stream and webhooks, with
resumption by cursor and an indication of skipped events. The receiving
runtime decides how to react. Support for MCP tools or ordinary resource
notifications alone establishes none of the wake or insertion behavior.

A first experiment could use an event to signal that the inbox changed.
Keep the mailbox authoritative. On a signal or a truncated stream, reconcile
outstanding deliveries by stable letter ID. A duplicate wake must be safe,
and advancing the event cursor must never mark a letter as consumed.
If the client process is absent, identify the component that can actually
start it. A stream held by that process cannot wake it after it exits.

Revisit **Gorynych-external** per client and version when a real integration
can demonstrate all of the following:

- Address the intended conversation among several sessions, including after
  reconnect. Verify authorization before exposing mail.
- Wake an idle recipient without a user prompt. Document who handles an
  offline recipient and what stays queued until it returns.
- Respect the difference between steering an active execution and starting
  a new one. Honor cancellation and holds.
- Recover from a duplicate event, a lost acknowledgement and a cursor gap
  without losing a letter or blindly injecting it twice.

Until then, keep managed delivery through the runtime and pull delivery for
outside clients. A successful experiment could replace the wake mechanism
for one harness without moving coordination into another process.

## Who owns what?

| Owner | Responsibility | Lifetime |
|---|---|---|
| Client | User intent, original request, key for each submission | Until the outcome is resolved or the user abandons the request |
| Bridge | Buffer unsent input and reconnect a live client | Connection recovery window, unless it promises durable queuing |
| Session Runtime | Route sessions, serialize access, enforce admission decisions and order observations | Live state and rebuildable caches where discovery permits |
| Adapter host | Keep running work and pending interactions reachable while the conductor restarts | Host incarnation and bounded replay window |
| Adapter | Translate native semantics and supply missing agent guarantees | As long as each emulated guarantee requires |
| Harness | Execute work and retain native conversation and attributes according to its contract | Native session lifetime and retention policy |
| Agent Coordination | Mail, holds, assignments, reports and parent-child relationships | Across restarts, until settlement, deletion or the applicable retention limit |
| Product settings and identity | Machine identity, user preferences, stable aliases and access policy | Across restarts, until changed or removed |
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

See [input evidence across cache loss](submission-evidence.md) for the
restart experiments and proposed retention boundaries.

### The bus is a client at the insertion boundary

Separate the promise to carry a letter from the promise to insert a
message. Coordination accepts a letter from the sender even if the
recipient is offline. When it submits input it acts as a client of
the same runtime as an interactive user. It does not need its own
transcript or a second public prompt ID for that reason.

| Owner | Minimum evidence while an obligation is open |
| --- | --- |
| Coordination as sender | Letter IDs, destination and incarnation, frozen batch membership and order, exact submission or enough to reproduce it, retry identity when supported, outcome and any unsettled read or report evidence |
| Insertion authority | Acceptance or refusal, public message ID and any required retry recognition. Preserve the exposed ID on retained replay. |
| Adapter | Native evidence and any private mapping needed to supply its public contract |
| Runtime | In-flight routing and correlation. Persist only evidence still needed by an owner after restart. |

For example, letters A and B can become one inbox prompt. After a lost
response the sender must know which submission contained A and B. A new
letter C cannot be appended to a retry of that submission. If a supported
retry key survives at the recipient, resend only under that same key and
within its guarantee. With uncertain acceptance and no such guarantee,
leave the outcome unknown. A deliberate follow-up for unread mail is a
new submission. An accepted insertion, provider consumption and settlement
of a report are separate facts.

The bus may need the returned public ID as a reference until settlement
or longer for promised provenance. It need not keep a second copy of the
recipient's ID mapping. Likewise a sender's retry key can be durable
without making the bus responsible for deduplication at the recipient.
Retaining an input forever is not an ACP requirement.

The target is to delegate insertion where the downstream contract permits.
Today the service can publish first, the mailbox checks a steered batch
against journal positions and the parent prompt, and the insert-only
extension can acknowledge handoff before a native record exists. Do not
drop that evidence until the corresponding guarantees have moved.
See [retry experiments](history-overlay-probe.md#retry-identity-at-the-insertion-boundary).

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

## Tests for the boundary

1. **Run without coordination.** Omit the peer tools, mailbox and assignment
   store. Exercise discovery, launch, attach, fan-out, reconnect and idle
   unload through ACP and AHP. Verify ordinary use makes no access to the
   coordination database.
2. **Replace the runtime.** Drive mail and delegation against a second
   implementation or a test double of the internal interface. It should
   need no access to conductor internals, journal files or host objects.
3. **Lose only derived state.** Discard the runtime catalog, transcript
   cache and indexes on a disposable installation. Rediscover sessions and
   rebuild available views. Preserve accepted mail, relationships and
   receipts. Verify that neither discovery nor replay causes a submission.

The third test is the limit of the statelessness claim. A fresh runtime
may start with empty caches. Durable obligations must still be reachable
at their owners. Configuration, machine identity and access policy also
survive independently of the cache.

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
The [history overlay decision](history-overlay.md) records the first cold
comparison, the two levels of fidelity and the remaining cross-adapter work.
Partial overlay coverage is a normal condition for sessions shared with CLIs.

## Open decisions

- Which native session addresses can we resolve without a persistent catalog?
- Which outside clients can wake the intended conversation from an MCP event?
- Which parts of a conversation should remain available when the harness
  deletes or rewrites its own history? Should search cover more than the
  source can still return?
- Which adapters can honor keyed retries across host changes? How will
  previously issued service receipts remain reachable during a transition?
- When delivery is uncertain, which promises require further reconciliation
  and which can end with an explicit unknown outcome?
