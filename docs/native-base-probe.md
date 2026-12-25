# Can an ACP history read repair a native stream gap?

Probe against `1c416e6`, 25 December 2026. **Keep the last committed
checkpoint.** Neither of the two read boundaries examined here establishes
a complete base at an ingress position.

## Source inspection

- Claude [v0.119.2-gorynych.2, v2 agent](https://github.com/Phoenix-/claude-agent-acp/blob/v0.119.2-gorynych.2/src/v2/agent.ts)
  supplies a local session guard to its [reader](https://github.com/Phoenix-/claude-agent-acp/blob/v0.119.2-gorynych.2/src/session-read.ts).
  A change in that guard can invalidate a read.
- Codex [v2.17.0-gorynych.1, readSession](https://github.com/Phoenix-/codex-acp/blob/8128d321da63420705901fe37df0643ffb626252/src/CodexAcpServer.ts)
  rejects a locally open or concurrently read session and checks its generation
  and open count while reading.
- Both can return a history cursor. Neither result binds that cursor to a
  Gorynych upstream connection GUID, root and exact ingress position.
  A second adapter process can have a different view of local ownership.
  Reading through it does not establish that binding either.

## Reproduction

[NativeBaseProbeTests](../tests/Gorynych.Tests/NativeBaseProbeTests.cs) uses
scripted v2 notifications through the real upstream projection for both
adapter names. It is a counterexample to treating the root marker as a
snapshot, not a measurement of how often real adapters interleave events.

1. Announce a child and send the root replay completion. At this boundary
   the original probe saw two updates in the window. Since preview isolation,
   the observer sees both updates while the live window stays empty and its
   cursor does not advance. The independent root remains readable after cleanup.
2. Send child history and its completion, then a root state update, all
   before the read response. The observer sees the later child history.
3. [Preview cleanup](../src/Gorynych.Service/UpstreamSessionRead.cs) calls
   ForgetSession. The window now reports a gap even from the root boundary.
   The read response's opaque cursor cannot bridge the discontinuity.
4. Open the root and request another preview. The service skips the upstream
   request. There is no new history or evidence of coverage.

[NativeReadRetriesAfterConductorRestartWithoutShadow](../tests/Gorynych.Tests/ClientV2FaceTests.Runtime.cs)
exercises an in-process host and temporary SQLite store. Evict unconsumed
updates, then publish another patch after the gap. A direct pull starting at
the gap's high-water mark succeeds. The durable receiver still reports a
gap after reopening the database. Its two original patches and checkpoint
remain intact.

## Next experiment

Test a host-owned base only for roots observed continuously from creation.
Fold the unfiltered producer stream before eviction and capture root and child
state with its position under one ordering guarantee. Reject unknown patch
semantics, unresolved dependencies and lost continuity. Interrupt between
capture and commit, then check that base plus tail reproduces a separate
uninterrupted fold. A bounded host unable to retain complete state must
still return a gap. Existing sessions with no verified starting point need a
producer-provided base or an explicit partial-history view.
