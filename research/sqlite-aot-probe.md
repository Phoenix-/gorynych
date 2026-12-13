# SQLite Native AOT probe

This standalone probe publishes with `-p:SqliteMode=system`, `static`, or `shared`. It checks WAL, a committed insert/update transaction, parameterized Unicode, and SQLite version. CI runs all modes on Windows, Linux and macOS. Sizes below exclude debug symbols.

| OS | System | Static | Shared |
|---|---|---|---|
| Windows x64, local | Pass, SQLite 3.53.4, 2,850,304 bytes, no AOT/trim warnings | Pass, SQLite 3.46.1, 4,326,400 bytes (+1,476,096); NU1903 on transitive SQLitePCLRaw.lib.e_sqlite3 2.1.10 | Pending CI |
| Linux x64 | Pending CI | Pending CI | Pending CI |
| macOS arm64 | Pending CI | Pending CI | Pending CI |

Linux system mode resolves `sqlite3` to `libsqlite3.so.0`, avoiding the development-only unversioned symlink. macOS uses the platform library. Static mode uses the third-party StaticLink.e_sqlite3 2.1.10.1 package and DirectPInvoke; its bundled SQLite is 3.46.1, so upgrading the transitive dynamic package does not update the static library. The NU1903 advisory must be evaluated against the actual static build before selecting it. Shared mode ships a native library alongside the executable.

Recommendation is pending all three OS results and security assessment. System SQLite avoids a bundled SQLite update obligation but its version varies by host; static gives a single executable but requires a maintained and patched static build.

References: [Microsoft provider selection](https://learn.microsoft.com/en-us/dotnet/standard/data/sqlite/custom-versions), [SQLitePCLRaw 3 changes](https://github.com/ericsink/SQLitePCL.raw/blob/main/v3.md), [Native AOT issue](https://github.com/dotnet/efcore/issues/36068), [static package](https://www.nuget.org/packages/StaticLink.e_sqlite3/2.1.10.1), [advisory](https://github.com/advisories/GHSA-2m69-gcr7-jv3q).
