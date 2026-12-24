# Which session facts must survive cache loss?

Storage audit for [#207](https://github.com/Phoenix-/gorynych/issues/207),
25 December 2026. Code baseline `2c213a6`. This applies the
[ownership proposal](ideal-architecture.md) to the current recovery paths
and [cold replay evidence](journal-cold-rebuild.md). This is a decision
record for the next experiments. It changes no file format or retention rule.

**Keep the journal for now.** Separate three questions before moving a
field. Who still owes an action? Who can prove how it ended? What must a
reader be able to see later? Each answer can expire at a different time.
A report can be delivered even after its transcript row is gone. A retained
row can show the correct text while proving nothing about delivery.

## What breaks on restart

[JournalObligationTests](../tests/Gorynych.Tests/JournalObligationTests.cs)
uses two in-process conductors in succession with real session and report
storage. It seeds a started report delivery and a journaled acceptance,
then simulates a rewind. All cases reopen with the same report text and
message ID. Both writers exercise each case.

| State before restart | Source for history import | Report after recovery |
| --- | --- | --- |
| Dispatch started, settlement missing | Old input still available for a verified Replace | completed |
| Dispatch started, settlement missing | Native input alone | uncertain |
| Report store already settled | Native input alone | completed |

The fixture seeds the insertion and checks that recovery sends no new
prompt or steer. It tests recovery decisions, not actual adapter acceptance.
The cold case plans from an empty history and installs the result over the
old journal. Even a backup left by Replace does not participate in this
decision.

[Report reconciliation](../src/Gorynych.Service/Conductor.ReportDelivery.cs)
checks the parent route, steered input, message ID, report origin, report ID
and attempt ID. A stale attempt cannot settle the current one. The
[report store](../src/Gorynych.Service/ReportStore.cs) already records the
claim, dispatch and settlement. Once settlement is durable, this particular
decision no longer needs the transcript. The first dependency to remove is
the interval between observing acceptance and recording settlement.

## Minimum information by obligation

The table describes logical ownership. It does not propose another copy
of fields that are already durable. Release points apply to the stated
decision only. Other users of the same evidence may outlive it.

| Obligation and owner | Evidence needed if the process exits | Earliest release or fallback |
| --- | --- | --- |
| Keyed prompt, current Runtime | Session, operation, key digest, stable message ID, Pending/Handed/Cancelled and last update in the [receipt sidecar](../src/Gorynych.Service/SessionJournal.PromptReceipts.cs) | Preserve issued receipts through the retry window. Explicit safe abandonment is distinct. An unresolved retry stays uncertain. |
| Interactive Steer, adapter and Runtime | In-flight routing and correlation while live. Retain the accepted service message ID while a host can replay acceptance. If keyed insertion is offered, preserve its separate receipt. | Release replay deduplication evidence when the producing host can no longer redeliver it. Historical visibility is a separate choice. No automatic retry on lost response. |
| Managed mail, Coordination | Ordered letter IDs, sender and recipient, bodies, batch membership, assignment generation where applicable, delivery attempt, dispatch and result in the [mailbox](../src/Gorynych.Service/Conductor.Mailbox.cs) | Keep until settlement and applicable reply, deduplication and retention obligations finish. A started handoff with lost confirmation is uncertain. |
| Unread Steer check, Coordination | Batch, confirmation phase, parent prompt and host, insertion position and its history identity, plus proof of an ordered agent step or a complete empty interval | Keep until the check is settled. Only proven absence of a step permits unread redelivery. A gap yields unknown. |
| Report delivery, Coordination | Producer identity and acknowledgement, parent, report and attempt IDs, route, message or prompt ID, dispatch phase and accepted result | Release transient acceptance evidence once the matching claim is durably settled. Retain report body, peer receipts and outstanding acknowledgements under [report policy](report-storage.md). |
| Spawn and delegation, Coordination | Parent and child identities, pending spawn, assignment ID, generation, revision, outcome and notice state. Preserve a proven originating call link if required. | Until the obligation and its notifications settle. Parentage and promised history can last longer. Never spawn again on replay. |
| Holds and policy, Coordination and product | Owner, sequence, release authority, notice backlog, outstanding stop line and target decisions | Through release and resolution of pending notices. A cache miss must never release a hold. |
| Host takeover, Runtime | Host identity and slot, outstanding prompt IDs, terminal claims and every producer's continuous coverage | Through reconciliation with the old host and any retained terminal reports. Never open a second writer just because the cache is empty. |
| Session visibility and identity, product | Durable address or rediscovery rule, aliases, parent route, deletion tombstones, draft and pending-spawn state, archive overlay, AHP URI and access decisions | While referenced or needed to override native discovery. Loss can resurrect hidden sessions or hide real ones. |

### Boundaries already visible in code

- [PromptV2Async and SteeringAsync](../src/Gorynych.Service/Conductor.cs)
  are different paths. The keyed prompt receipt lives beside JSONL. The
  public Steer path on this baseline does not promise keyed retries. The
  experimental internal steer prefix is a separate namespace. Mailbox keys
  and report attempt IDs have their own owners. A receipt proves a disposition,
  not historical content or that an agent read the message.
- The 24-hour receipt window slides on lookup. Older entries can survive
  while their message IDs remain in active history. Evicting JSONL can change
  a late retry. Preserve current behavior until a compatibility decision
  explicitly addresses that extension. SessionJournal.Delete removes the
  receipt file as well.
- [AgentStepAfter](../src/Gorynych.Service/SessionFeed.cs) depends on the
  enclosing execution and strict host order. A replayed position alone
  can point into a different history. Today [settlement](../src/Gorynych.Service/MailboxStore.cs)
  removes the read check on unknown without scheduling redelivery. This
  loses the distinction from a positive step for later inspection.
- [SessionRecord](../src/Gorynych.Service/SessionStore.cs) mixes ownership
  and progress. HostOf, HostSlot and HostPrompts protect takeover. HostSeen
  and OtherHostSeen suppress replay, including events never individually
  stamped in the journal. Keep the former and reconcile the latter against
  host backlog when invalidating a cache. Resetting all of them blindly
  can duplicate work.
- The conductor consults HasTurns during draft cleanup, cross-host opening,
  progressive open and peer listing for untitled sessions. Establish
  session existence independently before allowing eviction. Unknown history
  must not be interpreted as proof that a session was never used.

## What a historical view costs

The minimum for delivery safety is smaller than the minimum for a faithful
transcript. Select a retention promise per view before designing storage.

| Required view | Minimum additional evidence |
| --- | --- |
| Native conversation only | Rebuildable source, session address, coverage and a valid base for patches or terminal deltas. Expose a gap if unavailable. |
| Native input with Gorynych attribution | A proven link scoped to the session and route, origin and sender, delivery or assignment identity, input mode and consistent content. Preserve ordered source IDs for a batch. |
| An input that native history omits | Exact ordered content blocks or a retained immutable body reference plus a proven place in the conversation. Without placement, expose the gap or show a separate service record. |
| Exact input delivered to the harness | Preserve the actual combined input or immutable components and a reproducible rendering. A hidden unread replay or a pending stop line can differ from what the client saw. |
| Exact historical end of execution | Prompt and execution identity, outcome, and whether the host supplied it or the service closed the turn. Distinguish an inferred cancellation from a later authoritative result. |

[HistoryCatchUp.RestoreFacts](../src/Gorynych.Service/HistoryCatchUp.cs)
already requires a unique matching input ID, consistent metadata and equal
content. It tolerates plain text rechunking. It does not transplant prompt
ownership, positions or host order. Never use proximity, a generated
display ID, or text alone as the join for a durable action.

The Claude sample included five ordinary Steer inputs absent from native
replay and a sixth peer Steer. Preserving identifiers alone would still
lose visible text. Likewise the [mailbox limits](storage.md) allow eligible
terminal rows to leave before 90 days under count or byte pressure.
A reference to such a row cannot promise a longer transcript lifetime.
If preserving a visible input matters, pin its body for that lifetime or
retain it with the history. This does not require archiving every tool delta.

## Order of work

1. **Report Steer first.** Test the exact ordering of the host acceptance,
   durable claim settlement, transcript publication and host acknowledgement.
   Use the existing report attempt as the owner. Demonstrate recovery on both
   sides of each write, including a failed settlement, stale attempt and
   duplicate host event. Retain journal reconciliation for old in-flight
   claims. A second uncoordinated write alone leaves a crash window.
2. **Unread mail next.** Determine whether a settled read result can replace
   retaining a whole execution interval. Until then keep the evidence for
   pending checks or explicitly accept unknown. Reuse the same host order
   and execution binding as the live path.
3. **Separate lifecycle from cache progress.** Exercise takeover, an
   untitled nonempty session and a draft with unavailable native history.
   Reject obsolete client positions, reconcile host coverage and invalidate
   the native mark with its base. Test that opening history issues no input.
4. **Choose the history promise.** Decide whether a lost ordinary Steer can
   appear as a gap. Measure the cost of retaining only missing service inputs
   and verified links before choosing a storage layout. Keep the current
   mixed reader and ship compatible readers first if new facts are needed.

None of these steps needs a new universal event store today. An eviction
experiment is safe only when every unresolved decision above still has its
evidence or a deliberate, observable fallback.
