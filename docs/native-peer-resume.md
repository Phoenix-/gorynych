# Peer tools on existing pilot roots (#207)

This experiment runs on private pipes with temporary service data, one
selected ACP v2 adapter per service, no production peers and no journal.
The external coordinator owns the mailbox. The editor can view a root
before the coordinator has any authority to send on its behalf.

## Opening steps

1. The test supervisor chooses the exact existing writer IDs. It generates
   one random token and server name per opening, and starts the isolated
   service with a separate `--native-test-peer-pin` for each one. The pin
   is the SHA-256 digest of the adapter, root, name, private pipe and token
   serialized as a JSON array. Only direct test launches with explicit
   `--native-test-write-root` entries accept pins. Remembered settings
   and bridge startup omit them.
2. Open the root with an ordinary reader. Wait for a complete history,
   idle foreground, no background work and a live, writable route. A
   name in the catalog or a historical message cannot establish this.
3. On a dedicated direct connection, request
   [ACP v2 session/resume](https://agentclientprotocol.com/protocol/v2/session-setup)
   with `replayFrom.type` set to `start` and a single
   [MCP stdio server](https://modelcontextprotocol.io/specification/2026-07-28/basic/transports/stdio).
   The only supported command is this test service executable in
   `peers` mode with the approved pipe and token, an empty environment
   list and no extra arguments. The service rebuilds the declaration.
   A normal multi-tab RPC cannot be repurposed for this step.
4. Force a fresh adapter resume even when a short local replay is available.
   The host checks that this opening still covers the same idle position
   immediately before the write. A child update, a gap or a disconnected
   owner blocks it. An unrelated root can advance independently.
5. The supervisor waits for both dedicated connections to succeed before
   authorizing the exact letter and the linked reply. A tool call, an
   accepted envelope and a native insertion are different observations.
   The coordinator checks the message ID, target root and exact input.
   Session creation and history access alone grant no mailbox rights.

## Lifetime

A new reader can share a short replay. When another native resume is
necessary, ACP replaces the active MCP declarations. Claude ACP
`276c49c` calls `setMcpServers`. Codex ACP `8128d32` can refuse a refresh
during an active turn, a child operation or another pending opening.
The pilot forwards the same approved descriptor only while its dedicated
owner is still attached and the root is idle.

The service consumes a pin before attempting the upstream refresh.
A failed resume may already have changed the upstream tools. Closing the
dedicated connection invalidates the coordinator's permission. On the
next idle opening a refresh with an empty list removes the old declaration.
This does not promise immediate termination of an MCP subprocess in the
harness. A replacement coordinator needs a fresh grant. A normal service
restart has no saved grant. The test supervisor is responsible for issuing
new tokens when starting a new service.

This is a local integration fixture. It has no settings switch, persistent
registry, unattended enrollment or automatic resend. Existing user
sessions are outside the write tests.
