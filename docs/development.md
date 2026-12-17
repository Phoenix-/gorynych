# Development

How to build and test Gorynych, and the console tools that help with it. The architecture and
its decisions are in [design.md](design.md); a new adapter is checked against
[adapter-contract.md](adapter-contract.md).

## Build and test

You need the [.NET 10 SDK](https://dotnet.microsoft.com/download); a Native AOT publish also
needs the C++ build tools ([getting started](getting-started.md#or-build-from-source)).

```
dotnet build Gorynych.slnx
dotnet test --project tests/Gorynych.Tests                   # contract tests, no live agent
GORYNYCH_LIVE=1 dotnet test --project tests/Gorynych.Tests   # also runs Claude (haiku) and Kimi
```

## Test client

`tools/Gorynych.TestClient` (`gorynych-test`) is a console client that starts the service if it
is not running:

```
gorynych-test new --agent claude --cwd <folder> --wait-title 20 "first prompt"
gorynych-test list
gorynych-test prompt <session> "next prompt"
gorynych-test load <session> [--follow]
gorynych-test status | shutdown
```

## Adopting a terminal Claude session

`tools/Gorynych.AdoptClaude` (`gorynych-adopt-claude`) manually registers an existing terminal
Claude conversation, without changing the service or GUI. List saved sessions, then close the
original Claude process before registering the chosen session:

```
dotnet run --project tools/Gorynych.AdoptClaude -- --list
dotnet run --project tools/Gorynych.AdoptClaude -- --list --cwd <folder> --limit 100
dotnet run --project tools/Gorynych.AdoptClaude -- <session-id> --cwd <folder>
```

The service and other agents can keep running. Refresh the GUI session list/import dialog or
reopen the GUI to discover it. See
[manual adoption](getting-started.md#bring-a-terminal-claude-session-into-gorynych).
