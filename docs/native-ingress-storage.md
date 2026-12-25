# Native ingress storage experiment

[SQLite implementation](../src/Gorynych.Service/SqliteNativeIngressStore.cs) of
the Runtime pull contract. Tests use a dedicated temporary database. No
production path creates this store. The experimental tables are created by
the constructor and have no migration or retention policy yet.

An immediate SQLite transaction serializes the checkpoint comparison and
the entire write. A checkpoint belongs to a local adapter and root. Its
connection and position identify the upstream read boundary. The original
host is provenance. Each stored patch keeps its session, owner, history
flag, optional foreground interval and original JSON values before ACP
conversion. Order by next position and ordinal within the connection.
The connection counts other roots too, so no per-row host position can
be inferred. An empty filtered batch can advance the checkpoint.

After conflict or uncertain I/O, read the durable checkpoint and request
a fresh batch. Never reuse a previous batch with a different expected
cursor. Gap handling leaves the database unchanged. A future base install
must bind the replacement state to a proven upstream cut. The retained
tail alone cannot establish that cut. A client replay position and a host
delivery acknowledgement cannot substitute for this cursor.

Tests cover concurrent stores, rollback on the second patch, a discarded
commit response with a growing tail, root filtering, connection change,
eviction, and incremental reads across an in-process host handoff. This
does not exercise the production database or real harnesses.
