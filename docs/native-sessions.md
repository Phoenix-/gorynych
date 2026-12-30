# Native sessions on a local machine (#207)

The opt-in runtime serves the adapter catalog and streams history from
the adapter. The editor uses one existing provider per agent and keeps
each provider's ID. Use the standard `acp --agent codex-acp` and
`acp --agent claude-acp` commands on the same service endpoint. An
editor started after the service exited can start it through the existing
logon task or directly. Only one native bridge claims a cold launch.

## Standalone transport

A minimal service `settings.json` in a fresh service data directory follows.

```json
{
  "agents": ["codex-acp", "claude-acp"],
  "hosts": "on",
  "nativeSessions": true,
  "upstreamAcpV2": true,
  "noPeers": true
}
```

The service needs an explicit list of one or both ACP adapters, ACP v2
on both sides, AHP off and journal shadow off. The default installation
without this setting keeps the original storage and protocol behavior.
The isolated `--native-test-*` profiles still require their own pipe
and data folder and cannot be combined with this setting.

Each editor connection is scoped by its bridge. An unscoped connection
uses the configured default agent. Each call to
[ACP v2 session/list](https://agentclientprotocol.com/protocol/v2/session-list)
forwards one page with its opaque cursor and optional absolute workspace.
An empty string is a valid next cursor. Missing and null end the walk.
Adapter failures are errors. A failed page must never look like the end
of a successfully empty directory.

A restored tab can request [session/resume](https://agentclientprotocol.com/protocol/v2/session-setup)
before any list call. The conductor resolves its native workspace on
that connection and requires a complete replay from the beginning.
The catalog has no pilot selection limit. The bounded transport window
and the concurrent opening budget are independent of catalog size
and history length. A provider ID collision fails closed. Listing
a root never acquires the session or grants permission to send.
The adapter supplies the root ID for a new tab. Publication waits for
the creator's response and the activated reader.

See [streaming](native-streaming.md) and [input and Steer](native-steering.md)
for replay boundaries, insertion acknowledgements and disconnects.
No previous service journal, prompt receipt or ownership grant is
consulted. An unacknowledged input stays unresolved. Incoming editor
requests cannot supply peer credentials or select another provider.

## Maintenance

Use the usual `status`, `stop --agent <name>` and `start --agent <name>`
controls. A stop checks the host inventory as well as local turns and
questions. A surviving host may still own tabs before the editor has
reconnected. When no current idle position is available, a stop reports
the blocked session. Open that tab again to establish a complete read.
The host checks the position again at the actual close. An explicit
cancel remains a separate user action. A start releases the maintenance
hold and lets the next operation launch the adapter.
