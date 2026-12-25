# SQLite cut installation probe

[NativeCutStorageTests](../tests/Gorynych.Tests/NativeCutStorageTests.cs)
runs against temporary databases using the experimental SQLite patch store
on top of `b44b634`. No production path, schema migration or shared interface
changes. The test producer knows the complete text of one root and one child
from creation. It serializes capture with input. A history replay, an opaque
read cursor and a gap high-water mark cannot supply that guarantee on their own.

## Transaction

A test-only route authority writes a fresh attachment token and connection
for the selected scope. The installer acquires an immediate SQLite transaction,
checks this binding, compares the stored checkpoint with the caller's expected
checkpoint and rejects regression on the same connection. A different
connection can begin at a smaller position only with current source evidence.
The installer replaces the base, removes the obsolete test tail and writes
the new cursor in the same commit. Production retention is undecided.

Repeated delivery of the installed cut with byte-identical frozen state
returns unchanged even if the tail has since advanced. Different bytes at the
same cut conflict. A production producer needs stable state serialization or
a stronger identity rule. A read transaction loads the base and tail together.

## Observations

- Patches produced between capture and installation survive a fresh pull.
  Applying them to the stored base yields the same root and child text as
  uninterrupted production, including repeated identical chunks.
- If those patches were evicted, the next read reports another gap. No cursor
  advances until another complete cut is installed.
- An injected checkpoint failure after tail deletion rolls back base, tail
  and cursor together. A lost commit reply can be retried without clearing a
  newer tail. Another adapter using the same root remains untouched.
- A competing advancing patch commit and replacement from the same expected
  cursor cannot both win. Refreshing expected cannot authorize an older cut.
- Reattaching to the same connection can leave the cursor unchanged.
  The simulated binding rejects an old attachment's cut. A direct call to
  the current patch store still accepts the previous attachment's batch when
  its expected cursor matches. This negative control bypasses the link check
  in NativeHostRead to model a switch *after* that check. It demonstrates
  the limit of cursor comparison, not a reproduced production data loss.

## Open boundary

The simulation orders route changes and commits in the same database.
A real host can disconnect outside that transaction. Runtime and storage
must agree which event makes a new route authoritative and how commits are
ordered against it. Decide explicitly whether a verified range from a prior
attachment on the same continuous stream remains admissible. Where stale
writers must be rejected, apply the same guard to both patches and bases.
The check must not rely solely on host ID, current cursor, or a lookup
performed before waiting for a writer lock. No installable source or public
InstallBase API is introduced here.
