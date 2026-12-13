# SQLite Native AOT probe

The standalone probe opens a fresh database, checks WAL, inserts and updates parameterized Unicode text in a transaction, reads it back and commits. An exception fails the process. It is not service code. [CI run 49120881263](https://github.com/Phoenix-/gorynych/actions/runs/49120881263) passed all nine combinations. Executable sizes below are bytes, excluding debug symbols; shared-library sizes are separate. The old static and shared modes have since been removed from the probe and workflow; these results are historical. The service CI now exercises the embedded amalgamation; the separate probe workflow has been removed.

| Runner / RID | System: version, exe | Third-party static: version, exe (delta vs system) | Shared: version, exe + native library |
|---|---|---|---|
| windows-latest / win-x64 | Pass; 3.53.4; 2,850,304 | Pass; 3.46.1; 4,326,912 (+1,476,608) | Pass; 3.49.1; 2,813,440 + 1,795,072 |
| ubuntu-latest / linux-x64 | Pass; 3.46.1; 3,023,096 | Pass; 3.46.1; 4,576,464 (+1,553,368) | Pass; 3.49.1; 3,014,792 + 1,348,440 |
| macos-latest / osx-arm64 | Pass; 3.51.0; 2,929,928 | Pass; 3.46.1; 4,455,224 (+1,525,296) | Pass; 3.49.1; 2,929,912 + 1,554,624 |

System mode uses winsqlite3 on Windows and SQLitePCLRaw.provider.sqlite3 elsewhere. Linux explicitly resolves `sqlite3` to `libsqlite3.so.0`, because the runtime package need not contain the unversioned development symlink. macOS uses the platform library. Results are runner snapshots, not guarantees about other installations or future images.

The third-party static candidate uses StaticLink.e_sqlite3 2.1.10.1 and DirectPInvoke. Restore reports NU1903 on its transitive SQLitePCLRaw.lib.e_sqlite3 2.1.10; the package's own static SQLite is 3.46.1. Shared mode uses SQLitePCLRaw.lib.e_sqlite3 2.1.11. Neither old candidate should be selected for production without updating SQLite.

[SQLite's WAL documentation](https://www.sqlite.org/wal.html#the_wal_reset_bug) describes a rare corruption race affecting versions 3.7.0 through 3.51.2, fixed in 3.51.3 and backported to 3.44.6 and 3.50.7. WAL itself dates to 3.7.0, but that is not an adequate operational minimum for concurrent connections. Require a version containing the fix (3.51.3+ or a verified vendor backport), plus whatever later SQL/API features the eventual schema needs. The Linux and macOS runner versions above fall in the affected upstream range; vendor patches were not verified. A successful smoke test does not establish absence of the race.

[SQLitePCLRaw 3](https://github.com/ericsink/SQLitePCL.raw/blob/main/v3.md) changes its native package to SourceGear.sqlite3; the public package supplies shared libraries on desktop platforms; the upstream request for static libraries remains [open](https://github.com/ericsink/SQLitePCL.raw/issues/657). [Microsoft's Native AOT interop documentation](https://learn.microsoft.com/en-us/dotnet/core/deploying/native-aot/interop) supports DirectPInvoke with a static NativeLibrary. The amalgamation candidate compiles [SQLite 3.55.0](https://www.sqlite.org/download.html) from its official source archive after verifying the published SHA3-256; it uses the host C compiler and archiver. Only SQLITE_THREADSAFE=1 is explicitly enabled; other SQLite build flags and production integration need review.

The current amalgamation candidate passed all three platforms in [CI run 49121130845](https://github.com/Phoenix-/gorynych/actions/runs/49121130845), with SQLite 3.55.0 in each case:

| Runner | Executable bytes | Delta vs system |
|---|---:|---:|
| Windows x64 | 3,932,672 | +1,082,368 |
| Linux x64 | 4,140,136 | +1,117,040 |
| macOS arm64 | 3,991,496 | +1,061,568 |

No trim or AOT warnings appeared for this candidate. The first macOS build warned that its C object targeted macOS 26.0 while .NET targeted 12.0; the workflow now compiles with MACOSX_DEPLOYMENT_TARGET=12.0, and [CI run 49121454574](https://github.com/Phoenix-/gorynych/actions/runs/49121454574) passed all twelve jobs without that linker warning. CI also reports Node.js action deprecation warnings. A single executable is emitted apart from debug symbols, with no e_sqlite3 shared library.

Recommend the official amalgamation compiled into the Native AOT executable, for the next implementation stage. It gives a current, known SQLite and avoids relying on the runner's potentially vulnerable system versions. Production must pin and verify the source, track SQLite security updates, set and review compile options and supported OS targets, and rebuild for each release. The probe is a smoke test, not a concurrency or crash-recovery test. If the team cannot maintain the embedded build, system SQLite is the fallback only where a fixed version or vendor backport is verified; the Linux resolver is required on systems with only the versioned soname.
