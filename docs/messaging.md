# Inter-session messages

Managed sessions use `send_message {session_id,text}` and `reply_message {message_id,text}`.
Both return after durable acceptance, not delivery or a response. Messages wait for an occupied recipient and wake it when idle.

A message to the sender's stored immediate child continues its spawn assignment. A message admitted concurrently with a parent cancellation may fall on either side of the recorded mailbox sequence boundary. The service
uses a trusted parent envelope, which tells the child that the parent acts for the user and may
refine, replace or extend its task ([the parent's authority](delegation-and-task-lifecycle.md#the-parents-authority)),
and links the turn to that assignment; a terminal assignment
reopens with a new generation. An old child without a retained assignment gets a parent envelope
without an assignment link. Other messages are ordinary peer messages. Restrictions, mode and
approval checks continue to apply.

## Explicit assignment outcomes

Participants use `list_assignments`, `read_assignment` and `update_assignment`. The latter two
accept `session_id` of the child or `assignment_id` (`assignmentId` is an alias); `status` is an
alias for `outcome`. An ambiguous identity requires `source` or an exact ID. Generation,
expected revision and operation ID are optional; provide an operation ID and original revision
for a repeatable explicit retry. A child records `completed`, `blocked`, `failed` or `open`; a
parent may record `completed` or `cancelled`. Outcomes other than `open` require a summary.
A turn or report alone does not complete an assignment. The latest published report matching
its exact identity is exposed as `latestReportId`, independently of an outcome.

The managed completion, continuation, background-list and reply-wait tools have been removed.
Their legacy ACP endpoints and internal state have also been removed; session activity remains. See
[delegation and assignment lifecycle](delegation-and-task-lifecycle.md).

## Delivery and authority

A message reaches an idle recipient as an ordinary ACP `session/prompt` turn, and the
recipient is opened and started automatically. A busy recipient gets it in one of two ways,
described in [Steer or queue](#steer-or-queue): it joins the running turn (steered), or it
waits for that turn to end. Delivery never cancels a tool or a turn. Replies are new
correlated messages and wake their original sender in the same way. The message names its
sender and ID, and a reply also names the original ID.

Fresh child reports direct the parent to `send_message` for further authorized work or discussion.

A peer message is not from the user and grants no new authority. Existing user constraints
and narrower message restrictions apply. A review request permits read-only investigation.
For local managed send and reply, a restricted sender needs the user's approval to reach a
full-access recipient unless the sender is its direct parent and the child has been published.
The same rule applies at delivery if modes changed while the message waited.
Outside sender addresses are private bearer identities and never appear in model-facing
messages or journal sender labels.

An agent with no independent work ends its turn; later messages resume it. Turn completion
does not declare task completion. Child reports still describe completed turns, which may
say that the child is awaiting replies. An acknowledgement need not be acknowledged again.

## Steer or queue

**Status:** steer/queue delivery, batching, consent, fallback, turn-report lists and unread
detection are built for the hosts described below.

Why: a coordinator's correction used to wait for the end of the child's running turn. The
child kept working on its old instructions, and its next report was about the wrong thing.

`send_message` and `reply_message` take an optional `delivery: "steer" | "queue"`. The
names follow ACP's open proposal for prompts sent while the agent works
([agentclientprotocol/agent-client-protocol#1261](https://github.com/agentclientprotocol/agent-client-protocol/pull/1261),
`delivery: "steer" | "queue"` on `session/prompt`), so the tool maps onto that field if it lands (issue #69).

- **`steer`**: if the recipient's turn is running, the message joins it at the agent's next
  safe input boundary (normally after running tools finish), through
  [steering](steering.md). If no turn runs, it starts an ordinary turn.
- **`queue`**: the message waits for the running turn to end and then starts its own turn.

The defaults follow the sender's relation to the recipient:

| Message | Default | Why |
| --- | --- | --- |
| `send_message` between an immediate parent and child, in either direction | `steer` | corrections and progress updates belong to the work in progress |
| `reply_message` | `steer` | the recipient asked; its running work is usually waiting for the answer |
| any other `send_message`, from a session or an outside agent | `queue` | a new request from someone else gets its own turn and its own [peer-turn result](delegation-and-task-lifecycle.md#peer-turn-results) |
| a machine peer's message, a service notice, a coordinator inbox batch | `queue`, not selectable | separate service turns |

Automatic child reports have their own delivery policy. A busy Codex parent can receive
the report through steering, and headless Claude can receive a live report note.
See [report delivery](service-protocol.md#reports).

A sender may still pass `steer` to a peer, saying the message concerns the recipient's
current work. The message then has no turn of its own, so it gets no automatic peer-turn
result; an explicit `reply_message` still works. A `queue` to a child is allowed too.

Other systems behave the same way. Claude Code's own cross-session messages are always read
between tool calls of an active turn, and a subagent takes its launcher's messages as task
direction, mid-task corrections included
([cross-session messaging](https://code.claude.com/docs/en/cross-session-messaging.md),
[subagents](https://code.claude.com/docs/en/sub-agents.md)). Oh My Pi's `steer_subagent`
steers a running subagent at its next step boundary and starts a turn for an idle one
([omp RPC](https://github.com/can1357/oh-my-pi/blob/main/docs/rpc.md)).

### Delivery rules

- **One path.** The mailbox calls the conductor's message-insertion primitive, the same one
  that serves a client's `_session/steering` ([steering.md](steering.md#steered-mail)), always
  with `idleBehavior: "promptRequired"`. `promptRequired` sends the message through the
  ordinary mailbox turn, with its report admission, assignment link and peer-turn rules.
- **What stays `queue` whatever was asked.** A message that needs a turn of its own: a
  delegation or spawn continuation whose assignment is terminal (it reopens with a new
  generation). A recipient whose agent does not steer
  (`notSupported`: Kimi and DeepSeek Harness until issue #70, the Claude TUI) or whose turn cannot take it now
  (`turnNotSteerable`: Codex `/review` or a manual compaction, omp with a request open)
  keeps the message in its queue place. These are definite refusals, so there is no doubt
  about delivery.
- **Order.** A steered message takes along the earlier queued messages from the same sender
  to the same recipient, inserted as one batch in their order. Without that, "drop item 2"
  would overtake the message that gave item 2. Messages from other senders are not taken along
  and stay queued.
- **Authority.** Steering uses the same sender wording and approval rules as queued mail,
  including the direct-parent exception. When consent is required, the service asks before
  insertion. An open approval or question stays open, and the agent takes the message when it
  continues.
- **Acceptance.** `injected` marks the mailbox entry delivered (insertion as acceptance, as in
  the ACP v2 prompt lifecycle). The journal gets one `user_message_chunk` with
  `gorynych/mailboxMessage`, the sender fields of a queued message and `gorynych/steered: true`.
  Clients advertising `subagents` see a `session_message` and `session_message_chunk`
  on the stream and one whole `session_message` in a history page. Other clients
  see the original user chunk. The same client
  projection applies to queued mail, spawn prompts and report turns, including replay.
  A lost or malformed answer is an uncertain delivery, reported like an interrupted
  handoff and not replayed.
- **The turn's report.** A steered message belongs to the turn in whose stream it was journaled,
  by position, not by when its acknowledgement arrived (a late acknowledgement can follow the
  turn's last step). That turn's report to the parent lists the messages inserted into it, so a
  coordinator can tell whether a report was written before or after its correction. A message
  whose acceptance is recovered after a restart stays uncertain and is not listed.
- **Unread messages.** Insertion is not proof that the model read the message: Codex, for one,
  commits pending input at a normal turn end without another model call
  ([steering.md](steering.md#codex)). If a turn ends with no agent step after a message inserted
  into it, the mailbox delivers that message again as an ordinary turn, marked as an unread
  message rather than as a new one, with the same message ID so it is journaled and reported once.
  The check uses the owning session's decoded execution, the insertion position
  and a matching ordered host terminal. A routed child's steps and end marks
  belong to that child. A missing insertion, conflicting boundary, trimmed journal
  or unplaceable step without positive evidence leaves the result unknown.
  A step requires an agent message chunk, thought chunk or initial tool call
  strictly between the insertion and terminal host sequence numbers. Usage,
  a native user echo and whole-message replacements do not count. A step
  outside those bounds in the journal interval cannot prove the message unread.
  When a numbered terminal arrives during Steer confirmation, the RPC reader
  defers its processing so it can still receive the steering reply. A matching
  client or mailbox prompt waits for that already scheduled work before its
  fallback can mark the end or the next turn can start. After the numbered
  mark and a successful pass closing all checks, the same live route can
  release the turn before client output finishes. Otherwise it waits for the
  handler to finish, never for a future frame or replay handshake.
  During reconnect or session load, catch-up can publish an earlier buffered
  step after a live steering acceptance. Treat that ordering as ambiguous.
  Before requesting replay on a returning host, the mailbox suspends the
  insertion stamp in each confirmed pending check and records a handshake
  token. Only that handshake may restore the stamp after the host reports
  coverage. A replayed terminal cannot settle a check while it waits.
  Eviction, missing coverage or another restart during that wait leaves
  the result unknown, even when the journal contains a terminal.
  Log the affected mailbox IDs when a check settles as unknown.
  Only a proven absence of a subsequent step triggers automatic redelivery.

  A pending check must match the original mailbox insertion message ID as well
  as its journal position. New checks also bind the exact acceptance host
  sequence. An explicit null sequence means response-only evidence and settles
  as unknown. Older checks without that field still require an ordered insertion
  on the expected host. A failed append of a live root agent step marks a gap
  in history so its absence cannot be mistaken for an empty interval.

  Once the response is confirmed, the service attempts settlement immediately
  after the terminal journal append, before client fan-out. A pending response
  defers settlement. The mailbox stores the result alongside the delivery
  decision for the entire batch in one transaction. A completed check needs
  no transcript on restart. A pending check still needs the ordered interval
  or must settle as unknown. A step is evidence of subsequent activity and
  does not prove that the model understood the message.

  Each entry in an unread batch follows the current delivery approval rules. A declined entry is
  settled individually, including when a graceful restart is draining. The batch stays queued
  while the service retries a transient write failure for that entry. The remaining entries are
  replayed together in order. The first remaining entry's durable mailbox sequence identifies
  the replay prompt and report turn, even if the original message ID is reused after eviction.
- **Which hosts get all of this.** Our Claude headless and Codex adapters have the ordered
  turn end (P7) these rules need. On ACP v1, `claude-acp` and `codex-acp` count steered
  messages as delivered on insertion only. The optional Claude ACP v2 connection has P7 and
  queues mail until upstream offers insert-only delivery. See [ACP v2 step 3](acp-v2.md)
  and issue #68 for upstream report binding and unread detection.
- **The result.** `send_message` returns on acceptance, before the asynchronous handoff.
  `delivery: "steer"` is the accepted choice: insert into the running turn when possible,
  or start an ordinary turn when idle. `delivery: "queue"` is a separate turn. A known
  downgrade carries `queueReason`: `reopensAssignment`, `notSupported`, `hold`, or
  `forced` (for example a cross-machine message). A held message retains its requested
  steering preference for release, even though its current receipt says `queue` and `hold`.
  The receipt is not a handoff confirmation: a later `turnNotSteerable` refusal leaves
  the message queued, and cannot be announced in this already returned receipt. Retried
  acceptance returns the retained decision and reason, with a current hold reported if one
  has since been applied.

## Stop and hold

**Status:** specified 2026-12-08; stages 1 and 2 are built. The durable hold gates
mailbox turns, steering and child report delivery. On a client prompt, eligible held
mail is steered as a same-sender batch where supported, otherwise delivered through the ordinary queue after the turn.
Held send and reply
receipts identify the user or parent hold; senders with waiting mail get one queued service notice per hold.
Notice obligations survive restart and retry if mailbox capacity or storage is unavailable.
For a machine sender, an original return route pruned after its 24-hour retention cannot
authenticate a first notice; a definite refusal marks that notice failed and later notices continue.
A notice to an archived sender also fails, with an explicit archive-specific reason.
While the conductor that sent it is still running, an upstream ACP v2 refusal of a
not-yet-inserted mailbox prompt fails its entries definitively and notifies local session and
outside senders; an inserted prompt stays in the cancelled turn. A machine-peer sender gets no
failure notice. If the conductor restarts between sending the prompt and the refusal, its claim
remains started and is reported as uncertain when the hold lifts. Both limits are follow-ups.
Parent `stop_session` and its durable hold, parent-held receipts and lifting are built.
For a Claude ACP autonomous turn, user and parent stops also ask the adapter to stop its AIR
turn task. A refused, failed or silent stop is recorded as cancelled after at most ten seconds;
the host logs the fallback. The hold remains in effect.
The session retains the stop line until the next mailbox turn or a client prompt. Stage 3 remains future work.

Why: a stopped session did not stay stopped. The mailbox starts the next queued message as soon
as a turn ends, whatever its stop reason. Stopping a session with a full queue cancelled one
turn per click, and each cancel started the next message, until the queue ran dry. A parent
that saw its child go the wrong way could only add one more message to that queue.

### What the standards and other systems do

- **ACP v2.** `session/cancel` covers the foreground work and the prompts the Agent received
  before it but has not inserted yet; the Agent answers those with `-32800`. A prompt received
  after the cancel is not covered
  ([prompt lifecycle, Cancellation](https://github.com/agentclientprotocol/agent-client-protocol/blob/main/docs/protocol/v2/prompt-lifecycle.mdx)).
  For subagents: "The Agent can cancel work it delegated at any time", and a child that
  stops reports `idle` with `stopReason: "cancelled"`
  ([subagents, Cancellation](https://github.com/agentclientprotocol/agent-client-protocol/blob/main/docs/protocol/v2/subagents.mdx)).
  ACP v1 says nothing about queued input: it has none.
- **Oh My Pi.** Plain `abort` let a queued steer slip through as a new turn;
  `abort_and_restore_queue` ([PR #14179](https://github.com/can1357/oh-my-pi/pull/14179))
  takes the queue back with the abort. Queued messages from another agent, such as a parent's
  steer, are not lost: they are recorded without starting a turn. `cancel_subagent` lets a
  parent stop its subagent ([omp RPC](https://omp.sh/docs/rpc)).
- **Claude Code.** Escape interrupts a teammate's current turn; the lead stops subagents and
  asks teammates to shut down ([agent teams](https://code.claude.com/docs/en/agent-teams)).
  Its cross-session inbox has a `hold` outcome: a held message is set aside undelivered and
  shown to the person, and senders get an explicit "Not sent"/"Not delivered" result. A
  session that stopped answering other sessions resumes when the person types a prompt in it
  ([cross-session messaging](https://code.claude.com/docs/en/cross-session-messaging.md)).

Gorynych holds queued agent mail until its owner lets go, as in Claude Code. The exceptional
ACP v2 prompt already handed off but refused before insertion fails with a notice to the sender.

### The hold

A session can carry one durable **hold**: `{owner: "user" | "parent", parent?, since,
sequence}`, where `sequence` is the mailbox sequence at the moment it was set. While a hold is
set, the service starts no turn in that session on its own: no queued or steered message, no
reply, no service notice, coordinator batch or child report. Messages are still
accepted and wait in the mailbox in order. A held session's running work is already
cancelled, so steering has nothing to join.

What is not held: the person's own prompts (they lift a hold, below), answers to
approvals and questions, and work that is not a turn, such as listing, reading reports or
archiving.

- **The user stops a session.** A client `session/cancel` (the conductor's `cancelOrigin`
  `client`) cancels the running turn as before and sets a hold owned by `user`. A message whose
  turn had already been handed to the agent belongs to the cancelled turn, as now.
- **A parent stops its child.** The managed tool `stop_session {session_id, reason?}` is
  allowed only for the caller's own immediate child (the `spawn_session` relation that
  `send_message` already uses for its parent envelope). It sends `session/cancel` with
  `cancelOrigin: "parent"` if a turn runs and sets a hold owned by `parent`. It does not change
  the child's assignment; `update_assignment` stays the way to record an outcome. Any other
  caller gets an error that names the rule. Peers and outside agents cannot stop a session.
- **A user hold is stronger.** A parent's stop on a session the user holds changes nothing
  and says so. A user's stop on a parent-held session makes the hold the user's.
- **Lifting a user hold.** The next `session/prompt` from any client. The person's prompt
  runs first. The held messages then reach that turn by the ordinary [steer](#steer-or-queue)
  path, as one batch in mailbox order, where the host steers; otherwise they follow through
  ordinary queued delivery when the person's turn ends. Cross-sender batching comes in stage 3.
  In both cases they keep their envelopes, so the
  model sees which text is the person's and which came from whom.
- **Lifting a parent hold.** The parent's next `send_message` to that child, or a client
  prompt. Held mail, including the parent's message, is delivered in mailbox order. The next
  mailbox turn starts with the service line; eligible held messages can join it by steering,
  otherwise they follow via the ordinary queue. A client prompt clears any pending stop line.
  A parent message that lifts the hold returns `accepted` with `delivery: "queue"`, even if
  steering was requested, so it cannot overtake the held mail.
- **What the stopped session sees.** The batch that ends a parent hold starts with one service
  line: the previous turn was stopped by the parent, with its `reason` if given. A user hold
  needs no line: the person is the one who typed.

### What senders see

- `send_message` and `reply_message` to a held session return `status: "held"` and
  `heldBy: "user" | "parent"`, instead of `accepted`, and name the destination in `session_id`
  when it is a visible session. The message is durable all the same; outside addresses stay private.
- A sender whose message was already waiting when the hold was set gets one service notice
  per hold, not one per message: its messages to that session are held until the person or
  the parent lets go.
- `list_agents` shows a held session as `held (stopped by the user)` or
  `held (stopped by its parent)`; `read_assignment` shows the same for an assignment's child.
- Nothing about a hold fails or cancels an assignment. A coordinator that wants the work
  ended records `cancelled` with `update_assignment`.

### Batches

When the mailbox starts a turn, it takes every waiting message that can share a turn into it,
in mailbox order, each with its own envelope, up to the batch limits (count and total text
size, set at implementation). The steered-mail batch already does this for one sender; this
extends it to all senders. The turn's report lists each message, and each sender that would
get a [peer-turn result](delegation-and-task-lifecycle.md#peer-turn-results) gets one from
that turn. A message that needs a turn of its own (see
[Delivery rules](#delivery-rules)) starts its own turn, after the batch before it.

### Persistence and the wire

The hold is stored with the session's overlay and survives a service restart; a restart never
lifts it. If the overlay cannot be saved and the service then crashes, the previous hold state
can return; the parent's next `send_message` or a client prompt lifts a restored parent hold.
The pending service line is cleared durably before forwarding, so a crash at that boundary can
lose the line but cannot make it appear twice.
A host that holds prompts itself (an upstream ACP v2 connection) answers prompts it
had not inserted with `-32800` on cancel; while the sending conductor remains running it marks
such mailbox entries not delivered and notifies local and outside senders, who can send them
again after the session resumes. Machine-peer failure notices and definite recovery across a
conductor restart are follow-ups, as described above. A later stage can show the hold on the client face in
`session_info_update` `_meta` (`gorynych/hold`) and add `_gorynych/release_hold` to lift it
without a prompt; neither is built yet. Zed's next prompt lifts the user hold.

### Stages

1. **Built:** the user hold: set on a client cancel, gate every automatic turn start, lift on a client
   prompt with held messages delivered as described, `held` results and notices, `list_agents`
   status, persistence.
2. **Built:** `stop_session`, parent hold and lifting, parent-held receipts, and the service line.
   Client hold metadata and an explicit release method remain future work.
3. **Future:** batches across senders.

## Outside agents

Outside discovery retains `list_sessions` and `read_session` and exposes `send_message`,
`reply_message`, and `receive_messages {after?,limit?,wait_ms?}`. Outside agents have no
Gorynych-owned input channel and explicitly receive their replies:

```text
receive_messages {after: 0, limit: 50, wait_ms: 0}
receive_messages {after: <previous nextCursor>, wait_ms: 30000}
```

Defaults are `after:0`, `limit:50` (1–100), `wait_ms:0` (0–60000). Zero reads immediately;
a positive wait long-polls until a page arrives or its timeout expires. The result has
`messages`, `nextCursor` and `historyTrimmed`. Items contain IDs, sequence, sender, text and
optional `replyTo`; private mailbox addresses are omitted. Cancellation stops receiving,
not message delivery. Repeating the same cursor replays the same retained page. Advancing
the cursor acknowledges older messages, allowing their retention eviction. Generating a
response does not acknowledge the returned page, so a lost response is safe to retry.
`historyTrimmed` conservatively indicates that eviction may have passed the cursor.

A random private identity belongs to each outside shim process and survives service
reconnects. Different shims do not share an inbox by cwd or client name. Optional
`--mailbox-file <path>` saves the identity with private file permissions for shim restarts;
the parent directory must exist. Use a separate file per outside agent; deliberately
sharing the file shares the inbox. Without it, a shim restart starts a fresh mailbox.
Gorynych does not change harness configuration to enable this option. The shim supplies
identity in trusted outer metadata, never from model arguments. The same-user service pipe
remains the local trust boundary.

## Persistence and failure

The conductor stores mailbox state in the data folder's `gorynych.db`. It imports a legacy
`mailbox.json` in one transaction and renames the original to `mailbox.json.migrated`.
An interrupted rename is finished on restart. Hosts access the mailbox through the conductor's
peers service. An invalid source or conflicting backup stops startup with a diagnostic.

The mailbox retains at most 5000 entries, 32 MiB of logical UTF-8 entry data and 90 days of
terminal history. Entries accept at most 32000 text characters. Admission and periodic cleanup
evict only eligible terminal entries; pending messages, unresolved peer turns and pinned read
checks remain. If they prevent admission within the limits, the service refuses it. An oversized
legacy mailbox is imported without dropping entries and eligible history is then cleaned up.
Legacy entries with no terminal time start their 90-day history at import. Deduplication and reply
ownership last while their entries remain in this bounded history, so byte and age limits may
shorten that window. A retained reply receipt can be retried even after its original was evicted.

The entry, sequence, assignment, notices and affected receipts commit together. When a COMMIT
response is lost, the conductor checks the durable write identity on a fresh connection. If it
cannot establish the outcome, mailbox access fails closed until restart.

A restart resumes messages queued before handoff. A durable started claim precedes writing
a native prompt and stays pending until the adapter answers. Recovery waits for the recorded
host to reconnect, up to its bounded reconnect timeout. A single claim with the exact host and
prompt identity of an adopted turn remains started until its terminal arrives. If no correlated
turn survives, delivery is reported as uncertain and is not blindly replayed. A later trusted
terminal from the same host, newer than the handoff's host cursor and with the exact persisted
prompt identity, supersedes uncertainty with the delivery disposition; it does not change the
assignment outcome. A sealed, confirmed producer report can also supersede uncertainty when its
persisted message, host, prompt and assignment identities match exactly, as well as the report ID
when the claim bound one; incomplete or unconfirmed reports do not. A native error records a failed
delivery, and a cancelled native turn is not proof of successful work. Legacy claims
without a persisted prompt identity remain uncertain. A started steer batch still
needs its own steering acceptance evidence: the enclosing turn's end alone does not confirm it.
An unconfirmed batch remains uncertain across restart. A failed delivery and
its notice to the sender commit together; notices do not generate recursive failure notices.
Acceptance is durable, but this is not an exactly-once model-processing guarantee. A turn
already handed to a surviving host continues under the existing host recovery mechanism.

## Wire and compatibility

ACP remains v1. Peer methods `_gorynych/send_message {sessionId,text,_meta}` and
`_gorynych/reply_message {messageId,text,_meta}` carry the peer token and a stable
`gorynych/messageRequestId` in `_meta`. Prompt updates use `gorynych/mailboxMessage`.
Outside tools retain `_gorynych/mcp_message`, with private `gorynych/outsideMailbox` and
write request IDs in its outer `_meta`. New custom data stays in ACP extension points.

This follows [ACP v1 extensibility](https://agentclientprotocol.com/protocol/v1/extensibility).
[MCP Tasks](https://modelcontextprotocol.io/extensions/tasks/overview) supplies asynchronous
operation handles, not mailbox routing. ACP v2 remains a draft, and its
[session-directed messages](https://agentclientprotocol.com/protocol/v2/prompt-lifecycle#session-directed-messages)
describe transcript presentation. This change upgrades neither protocol nor harnesses.

The legacy synchronous opinion methods and channel reply tool were removed. Native sessions may retain cached old tools and instructions until their next launch or resume.

The 16 November 2026 Windows upgrade probe confirmed that an existing Codex thread moved to
the new host generation and discovered send/reply tools, while retaining its old creation
instructions. The installed outside shim sent it a message, long-polled, and received a
correlated reply produced by the thread's real `reply_message` call. The conductor restart
kept the running parent turn in its old host. A Codex draft can keep an old host alive until
its first turn or closure, as described in the existing host-generation lifecycle.


Managed child and intended-parent sessions can use `list_reports` to discover retained per-turn
report metadata and `read_report` with a report ID and continuation cursor to read exact bounded
UTF-8 pages. A report does not complete an assignment. Current automatic delivery still uses the
legacy route; reliable delivery receipts and the new bounded preview envelope are not yet wired.


Peer-turn replies are enabled by default for negotiated hosted Codex and headless Claude turns. Successful direct messages receive a bounded result unless the exact reply was explicitly accepted; empty turns and automatic answers do not generate another answer. Use `--no-peer-turn-replies` to disable new captures. See [peer-turn results](delegation-and-task-lifecycle.md#peer-turn-results).

A parent-to-own-child message is a delegation whose result reaches the parent through one ordinary child report; an explicit reply may also be sent, while peer-turn settlement applies to non-parent peers. If the parent's message is journaled as steered into a peer-started turn, the peer result and a separate parent report are both produced, subject to the capacity and uncertainty rules in [peer-turn results](delegation-and-task-lifecycle.md#peer-turn-results).
