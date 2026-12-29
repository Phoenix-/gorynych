# Streaming native history through the pilot (#207)

The [isolated pilot](native-pilot.md) uses the harness as the source for
each full replay. The connecting editor owns the view. Gorynych forwards
the stream and keeps the routing and lifecycle state needed to continue
the dialog. It has no cumulative byte or row allowance for a fresh replay
or for delivered live messages. It creates no history file.

## What crosses the wire

The editor and adapter use [ACP v2 session setup](https://agentclientprotocol.com/protocol/v2/session-setup)
with `session/resume` from `start`. The [subagent rules](https://agentclientprotocol.com/protocol/v2/subagents)
apply to native subagents. Each announced address needs its own
`replay_complete`. Independent interactive tabs have their own root IDs.

1. The conductor reserves a read on the current host connection and starts
   receiving pages while the adapter is still replaying. The existing
   private host control RPC carries a per-opening token, root and successive
   page numbers under `_meta`. Neither the agent nor the editor gets this
   control data. A different connection cannot advance or release the read.
2. [NativeIngress](../src/Gorynych.Service/NativeIngress.Relay.cs) can queue
   two pages per opening. The next page applies backpressure to the ordered
   adapter reader. A page closes at 256 updates or about 512 KiB. An ACP
   notification stays whole, so the final notification can exceed that target.
   The reader, writer and JSON encoder also hold in-flight frames. The
   process working set also includes those copies and the runtime.
3. [The service](../src/Gorynych.Service/SessionFeed.NativeRelay.cs) checks
   each address and validates the opening as it goes. It sends full pages
   immediately. It waits for the ordered upstream response before sending
   the final page. The response position must agree with the end of the
   stream. A live update after the response cannot complete a broken
   opening. Historical tool content and terminal output go directly to the
   client without a second compatibility transcript or a permanent index
   of completed messages.
4. Only a successful downstream response activates a reader. A failed
   opening can expose a prefix. A marker confirms the replay of its own
   address. It grants no input rights. Missing child markers, unknown
   ownership, a changed route or a gap fail the opening. The client can
   retry from the beginning. A disconnect releases blocked page writers.
5. The deadline for a downstream write applies per notification.
   During automatic reattachment the pilot bridge measures inactivity on
   the replaying root and its unfinished children. Traffic from another
   tab cannot hide a stall. There is no deadline for a complete history
   while those notifications keep arriving.

## Joining and reconnecting

A short opening can be shared. The live feed retains up to one page of
delivered content to serve a quick join. After that window moves, a late
reader of an idle root gets another full adapter resume. Readers already
on that root see only live changes. The service joins the new reader at
the exact host position of the reply and appends any later updates once.
Opens of the same root serialize. Different roots can replay concurrently.
A slow reader can apply backpressure to other traffic sharing the same
ordered adapter connection.

There are still limits on lag. The host has a bounded live ring. A reader
that cannot catch up with the live feed can lose its subscription at
65,536 outstanding rows or 64 MiB of outstanding payload. The service
discards delivered rows as the readers advance. A gap requires an explicit
new opening. The pilot also keeps current ownership, subagent addresses
and unfinished work for routing and lifecycle decisions.

A busy adapter can be waiting for approval or running a foreground or
background task. Opening another reader in that state requires a complete
retained opening. If the prefix has left the buffer, the service refuses
that join until a new full resume is safe. The same constraint applies to
taking over a busy tab after a service restart. A fresh idle resume works
independently of the previous history length. An old cursor or a successful
replay never authorizes resending a prompt.

## Verification

Run the following in a test checkout with .NET 10. The scripted source and
the checker generate and consume one message at a time. The large run
sends 70,000 history messages per read, followed by 70,000 live messages
with two readers. Each message contains 1,792 ASCII text bytes. The two
profiles switch the order of the direct reader and the stdio bridge.

```powershell
$env:GORYNYCH_TEST_STREAM_ROWS = '70000'
dotnet test --project tests/Gorynych.Tests -c Release --filter 'FullyQualifiedName~NativeProcessStreamsFromStartThenContinues'
$env:GORYNYCH_TEST_STREAM_ROWS = $null
```

Set `GORYNYCH_TEST_STREAM_SLOW=1` for the default-size run to delay the
first reader by 150 ms for each of the first 768 messages. The test
records first-message and total times and peak working sets. The default
run also exercises the join and the next input. The separate
`NativeProcessStreamsTwoCommandHistoriesIndependently` check interleaves
two command histories on one host. It checks address, order, tool content,
terminal output and both live continuations. It accepts a test fixture
directory via `GORYNYCH_TEST_STREAM_PAIR` with `left.jsonl` and `right.jsonl`
in the format generated by the test. Keep user data out of fixtures.
