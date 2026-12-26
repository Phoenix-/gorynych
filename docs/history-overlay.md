# History overlay and recovery

Design decision for [#207](https://github.com/Phoenix-/gorynych/issues/207).
This describes the target. The current [storage contract](storage.md) and
journal remain in force. No deployment, database migration or wire change
follows from this decision.

## Partial coverage is normal

A session may begin in a native CLI, continue through Gorynych, run in
another client and later return. Gorynych can observe only some intervals.
A first import with no local history is an ordinary case. An absent fact
means unknown, even between two fully observed turns.

Use one assembly algorithm for two levels of fidelity. Where evidence
survives, reproduce the observed history, including original identities
and ordering where promised. Elsewhere present the history the adapter
can actually reconstruct, enriched by any independently verified facts.
Both levels may occur in one conversation. Losing the entire overlay is
an incident, handled by the same reconstruction path as an empty overlay.
Losing an outstanding obligation has different consequences.

| Owner | Examples | Lifetime |
| --- | --- | --- |
| Harness through its adapter | Native messages, tools, results, attachments available on resume | Subject to native retention, edits and capability |
| Optional transcript cache | Reconstructible bodies, chunks, indexes and replay positions | Bounded and replaceable once dependencies are removed |
| History overlay | Proven service/native ID pairs, turn boundaries and otherwise unavailable chronology | Target the life of the session, including archive, with size safeguards |
| Coordination | Mail, spawn relationships, delivery attempts, unsettled work and retry promises | Each obligation's own settlement and retention rules |

These are logical boundaries. They do not require new processes or separate
database files. The history overlay concerns events. The existing session
attribute overlay also holds unrelated facts such as display preferences.

## What to keep

Start with what a user would see after importing a CLI session. For each
additional field ask which consumer needs it, who can reproduce it, and
whether it must survive eviction. Distinguish a fact absent in the native
store from a fact the adapter omits on resume. Prefer fixing the adapter
when it can expose a stable native fact. Carry a single ID end to end
when the provider can preserve it. Otherwise retain only proven scoped
bindings needed by consumers. Text, proximity and repeated questions
cannot prove identity.

Keep the overlay sparse. Anchor extra observations to durable identities
within the session and record their local order. Preserve a link only
where both its identity and meaning are supported by evidence. Do not
invent boundaries from alternating speakers, infer consumption from an
echo or insert an unanchored event into a guessed gap. If a body is missing,
an ID cannot restore it. A promise to preserve missing content requires
an explicit archive or a separate owner such as the mailbox.

The target is no routine rotation of small overlay facts. Measure growth
before selecting limits. On abnormal growth, preserve obligations, report
loss of coverage and stop optional collection before exhausting storage.
Archiving keeps the overlay. Confirmed deletion can retire it when no
remaining relationship or delivery requires that evidence. Never recreate
access to a deleted child through a retained historical link.

## Recovery and migration

Invalidate client positions, host cursors, native marks and derived indexes
when rebuilding an incompatible cache generation. Preserve active work,
receipts and coordination independently. Read native history from a proven
boundary, normally the beginning. An unavailable or trimmed source yields
partial history. A new snapshot can replace client state only with a fresh
cursor. Opening, replaying, scrolling and searching cannot submit work.
Apply these rules before either ACP v2 or AHP projection. Each face must
respect its own snapshot and reconnect semantics.

In the [cold Codex experiment](native-hybrid-pair.md#cold-reconstruction-of-the-three-turn-codex-fixture)
all ten messages survived complete recorded replay. Five service user IDs,
four turn ends and the start of the tool were absent from the rebuilt
journal. One Steer binding survived in a receipt. A missing Steer remained
missing. A changed native ID did not match even with identical text.
After the 24-hour retry window the original journal could still pin the
receipt by service ID while the rebuilt journal could not. Incidental
retention is unsuitable as a retry guarantee. This fixture establishes
neither general Codex completeness nor Claude or AHP parity.

Before any cutover, inventory both harnesses across native storage, actual
resume and service observations. Exercise complete, partial, missing and
contradictory overlays. Measure bytes including SQLite pages and indexes.
Consider extracting only verifiable unique facts from old journals where
the native source can reconstruct the rest. Preserve legacy history where
it cannot. Keep the compatible reader, backups and rollback path until
the comparison proves the promised view and recovery behavior. Today's
journal still carries recovery evidence. Deleting it is unsafe.

See the [offline measurements and identity checks](history-overlay-probe.md).

## Adapter-owned persistence

Keep the core independent of the harness. Assign each fact to the component
that can interpret it and is responsible for preserving its meaning.

* The adapter interprets native identifiers, fork lineage, compaction,
  local files and provider-specific retry behavior. Prefer a deterministic
  read from native state. Persist an adapter-private mapping or receipt
  only when necessary to provide a guarantee the adapter offers.
* Runtime accepts evidence in the adapter's public identity space. It
  does not parse a rollout or reconstruct a missing native link. The
  adapter can use a stable opaque ID different from its internal IDs.
* The service owns a binding if it exposes a distinct stable ID itself.
  Its overlay needs only the exposed ID, the scoped adapter-facing ID
  and evidence for the binding. If the adapter can preserve the exposed
  ID itself, no service mapping is needed. A shared ID never grants access
  across sessions or incarnations.
* Coordination owns the service's delivery obligations even when the
  adapter or its private storage is unavailable. An absent mapping cannot
  authorize resending an uncertain operation.

A shared physical database is an implementation option. Keep a separate
namespace, migrations, retention and recovery policy per adapter and
profile. The service can provide storage and budgets. Only the owning
adapter interprets its records. Avoid cross-owner SQL joins and reliance
on transactions spanning a remote adapter and the service. In-process
namespaces help ownership but cannot isolate an untrusted process with
file access. Do not hand an external adapter the service database path or
credentials. External adapters can use their own store.

Test the boundary by replacing one adapter with another that preserves
the same public guarantees. The core's assembly code should remain
unchanged. A missing historical alias can reduce fidelity. Missing proof
for a promised retry guarantee must instead leave the outcome unknown.
