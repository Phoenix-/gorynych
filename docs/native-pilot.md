# Isolated multi-session pilot (#207)

This profile combines [multi-session discovery](native-multi-session.md)
and [plain text submission](native-process-integration.md) on one hosted
ACP v2 connection. It is an experiment with a dedicated pipe, directory
and adapter. The ordinary service and the peer tools are outside this run.

## Access

Start the [isolated process](native-process-integration.md#activation-and-ownership)
with `--native-test-mode pilot`. Repeat `--native-test-write-root ID`
for each existing dialog that can receive text. Repeat
`--native-test-root ID` for each additional viewer. The two sets must be
disjoint. IDs are opaque and case sensitive. An ID in neither set stays
outside the selection even when the adapter lists it in the same folder.
Changing a bridge argument cannot reconfigure an existing service.
Keep the same selection on all launchers for that pipe.

The selection grants access to a dialog on this service. Each connection
still needs its own successful [active session](https://agentclientprotocol.com/protocol/v2/session-setup).
The adapter can further restrict input. An interactivity update from a
writable session cannot unlock its neighbor. A viewer cannot submit,
cancel a turn or answer a permission request. The test service only accepts
unkeyed [text prompts](https://agentclientprotocol.com/protocol/v2/prompt-lifecycle).
The response carries the ID assigned by the adapter. A missing reply
never triggers an automatic resend. A root, an entity kind and an ID
identify one visible message. Its text or ID alone cannot do so.

The [process tests](../tests/Gorynych.Tests/ClientV2FaceTests.NativeProcessPilot.cs)
use both adapter names with a [scripted ACP agent](../tests/Gorynych.FakeClaude/NativeProcessPilot.cs).
Two editable roots and a viewer have the same starting question and
message IDs. Two connections take turns sending identical input.
Closing a tab withdraws that connection's access while the other client
keeps reading and writing its own active sessions.
