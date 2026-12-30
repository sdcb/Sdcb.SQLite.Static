# Sdcb.SQLite.Static

[![Build and test](https://github.com/sdcb/Sdcb.SQLite.Static/actions/workflows/build.yml/badge.svg)](https://github.com/sdcb/Sdcb.SQLite.Static/actions/workflows/build.yml)

Link SQLite 3.54.1 into a .NET NativeAOT executable. The resulting app needs no separate SQLite DLL, shared object, or dylib. The package supplies native archives and MSBuild integration. Choose your own managed database API.

## Try it with Microsoft.Data.Sqlite

Use a .NET 10 console project with the [NativeAOT prerequisites](https://learn.microsoft.com/dotnet/core/deploying/native-aot/). Before the first release, download the `package` artifact from a successful workflow and add the extracted directory as a local NuGet source.

```xml
<PropertyGroup>
  <PublishAot>true</PublishAot>
</PropertyGroup>
<ItemGroup>
  <PackageReference Include="Sdcb.SQLite.Static" Version="3.54.1" />
  <PackageReference Include="Microsoft.Data.Sqlite.Core" Version="10.0.16" />
  <PackageReference Include="SQLitePCLRaw.provider.sqlite3" Version="3.0.5" />
</ItemGroup>
```

```csharp
using Microsoft.Data.Sqlite;
using SQLitePCL;

raw.SetProvider(new SQLite3Provider_sqlite3());
using var db = new SqliteConnection("Data Source=:memory:");
db.Open();
using var cmd = db.CreateCommand();
cmd.CommandText = "SELECT sqlite_version()";
Console.WriteLine(cmd.ExecuteScalar());
```

Publish with `dotnet publish -c Release -r linux-x64`, replacing the RID as needed. Run the executable in the publish directory. See [the smoke test](tests/Program.cs) for managed callbacks and file-backed queries.

Use the **Core** package above. The regular Microsoft.Data.Sqlite package pulls in a different SQLite bundle. Direct P/Invoke consumers can import the name `sqlite3`. The buildTransitive target registers it with NativeAOT as a direct import. A regular JIT run still needs a dynamic SQLite library.

## Build matrix

| OS / libc | RIDs |
|---|---|
| Windows | win-x64, win-x86, win-arm64 |
| Linux, glibc | linux-x64, linux-arm64, linux-arm |
| Linux, musl | linux-musl-x64, linux-musl-arm64, linux-musl-arm |
| macOS | osx-x64, osx-arm64 |

The Linux ARM32 jobs cross-compile for hard-float ARMv7 and use QEMU for execution. Use the archive matching the target libc. The final linker and the app's other dependencies determine the minimum OS and glibc versions.

Static SQLite does not automatically make the entire application static. For a minimal musl application with the required static libraries installed, see [the CI publish flags](eng/Build.cs). Test your app's TLS, globalization and other dependencies separately.

## Source and validation

[eng/Build.cs](eng/Build.cs) verifies the SHA-256 of the official SQLite amalgamation before compilation. Builds enable thread safety, FTS5, RTree, column metadata, DBSTAT, math functions, STAT4, session and pre-update hooks. CI verifies each archive in the NuGet package, publishes a consumer for every RID, inspects native dependencies, then checks callbacks, FTS5, RTree, file persistence and integrity.

Run the single-file build driver from the repository root with the .NET 10 SDK. It uses only the .NET standard library. Install the matching MSVC tools on Windows, Xcode tools on macOS or Docker on Linux.

```sh
dotnet eng/Build.cs native win-x64
dotnet pack -c Release -o artifacts/package
dotnet eng/Build.cs test win-x64
```

Replace `win-x64` with your target RID. The example makes a local package for the archives on hand. For a full release build, collect all eleven archives under `artifacts/native/<rid>/` and run `dotnet eng/Build.cs pack`. This also checks the package layout and hashes each embedded archive against its input. Run `dotnet eng/Build.cs check` to repeat verification. Keep only one package version in `artifacts/package`.

Linux ARM32 builds target an Ubuntu runner with Clang, Docker and QEMU binfmt. The test uses sudo to install ARM binutils and extract the target sysroot. See [the workflow](.github/workflows/build.yml) for runner setup.

## Maintenance

Use `dotnet eng/Build.cs upgrade <version>` to verify the official sqlite3.c SHA3-256 and refresh the version and archive pin. After the full main build passes, pushing the matching `vX.Y.Z` tag publishes that tested package to NuGet and GitHub Releases. See [release checks and recovery](RELEASING.md).

Integration code is [MIT licensed](LICENSE). [SQLite is in the public domain](https://sqlite.org/copyright.html).
