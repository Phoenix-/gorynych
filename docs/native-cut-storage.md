# SQLite cut installation probe

[NativeCutStorageTests](../tests/Gorynych.Tests/NativeCutStorageTests.cs)
runs against temporary databases using the experimental SQLite patch store
on top of `032d359`. No production path, schema migration or shared interface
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
  In the first experiment (`079d38b`) cursor comparison alone allowed a
  previous attachment to commit. The same test now rejects both stale
  writes, even a duplicate cut with an identical payload.

## Route changes

The [experimental route owner](../src/Gorynych.Service/SqliteNativeIngressStore.Route.cs)
uses one row per local adapter and root. The commit of a route change is
the ordering point. A writer that commits first keeps its progress. A writer
that reaches the transaction after the change must present the new binding.

1. Prepare one change with an expected predecessor token, fresh token and
   upstream connection. Revocation uses a fresh token with no connection.
   Only a never-registered scope accepts an absent predecessor. Old
   unbound test callers work only until the first registration.
2. Compare the predecessor inside an immediate transaction. On uncertain
   I/O, reread the binding. Retry the same decision with the same token.
   A stale registration or revoke cannot replace a successor. Never refresh
   the predecessor of an old decision.
3. Bind a writer to that token before pulling from the selected link. Both
   the patch transaction and test installer check token and connection
   inside their writer transaction before accepting even an unchanged result.
   A response cannot register itself. After conflict, discard it and pull
   again through the current attachment.

[Route tests](../tests/Gorynych.Tests/NativeRouteFenceTests.cs) cover
concurrent registrations, failed rotation, delayed revocation and retries.
The [host handoff test](../tests/Gorynych.Tests/ClientV2FaceTests.Runtime.cs)
reopens SQLite with the upstream host still running. After rotation the old
writer conflicts and the current writer persists the unconsumed suffix once.

## Binding a diagnostic writer to a host attachment

[NativeWriter](../src/Gorynych.Service/AgentHost.NativeWriter.cs) reserves
one diagnostic reader per root on an AgentHost. The caller supplies the
expected predecessor token for this decision. The selected private link must advertise
a nonempty upstream GUID in its negotiated native read handshake. A legacy
link without that identity cannot open a diagnostic writer. No pull is needed
for registration. Every response, including a gap, must match the advertised
GUID. The normal host route stays available.

The writer becomes available after SQLite accepts the change and a final
check under linksGate confirms the reservation. Closing or replacing the
route cancels the reservation even when the same link later reopens the
same root. Removal signals asynchronous cleanup. Registration must finish
before cleanup can revoke its token, including when its outcome is uncertain.
No database work runs under linksGate. Observe Completion or await disposal
to detect a failed revoke. On I/O failure reconcile the durable route before
making another decision.

SQLite orders commits with revocation. A batch that passed its local check
can still commit before revocation wins the transaction. Once revocation or
replacement commits, the old token cannot commit even with the same GUID
and checkpoint. The [same-link test](../tests/Gorynych.Tests/ClientV2FaceTests.NativeWriter.cs)
holds a response across that boundary. The restart test exercises automatic
revocation and fresh registration while the host stays alive.

Only tests open this writer. A live experiment still needs a single owner
to schedule pulls off the RPC reader, handle conflicts and shutdown, and
bound the diagnostic database. No public InstallBase API is introduced.
