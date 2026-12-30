using System.Diagnostics;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text.Json;

const string Usage = "dotnet eng/Build.cs native <rid> | pack [--from-ci] | check | test <rid>";
if (args is [] or ["--help"] or ["-h"])
{
    Console.WriteLine(Usage);
    return 0;
}

try
{
    using var matrix = JsonDocument.Parse(File.ReadAllBytes("eng/matrix.json"));
    var targets = matrix.RootElement.GetProperty("include").EnumerateArray()
        .Select(t => t.GetProperty("rid").GetString()!).ToArray();

    switch (args)
    {
        case ["native", var rid] when targets.Contains(rid):
            await BuildNative(rid);
            break;
        case ["pack"] or ["pack", "--from-ci"]:
            if (args.Length == 2)
            {
                foreach (var target in targets)
                {
                    var name = ArchiveName(target);
                    Directory.CreateDirectory($"artifacts/native/{target}");
                    File.Copy($"artifacts/download/native-{target}/{name}", $"artifacts/native/{target}/{name}", true);
                }
            }
            Run("dotnet", "pack", "Sdcb.SQLite.Static.csproj", "-c", "Release", "-o", "artifacts/package");
            CheckPackage(targets);
            break;
        case ["check"]:
            CheckPackage(targets);
            break;
        case ["test", var target] when targets.Contains(target):
            Test(target);
            break;
        default:
            Console.Error.WriteLine(Usage + "\nSupported targets: " + string.Join(", ", targets));
            return 2;
    }
    return 0;
}
catch (Exception ex)
{
    Console.Error.WriteLine(ex);
    return 1;
}

static string ArchiveName(string rid) => rid.StartsWith("win-") ? "sqlite3.lib" : "libsqlite3.a";

static async Task BuildNative(string rid)
{
    const string Url = "https://sqlite.org/2026/sqlite-amalgamation-3540100.zip";
    const string Sha256 = "0a9c8e34352dad46006aa82836d5383bff9dc6bc9ce5a60553c05aa30e6ad1f9";
    string dir = Directory.CreateDirectory($"artifacts/native/{rid}").FullName;
    using var client = new HttpClient();
    byte[] data = await client.GetByteArrayAsync(Url);
    if (Convert.ToHexStringLower(SHA256.HashData(data)) != Sha256)
        throw new InvalidDataException("SQLite archive SHA-256 mismatch.");
    using var zip = new ZipArchive(new MemoryStream(data));
    zip.GetEntry("sqlite-amalgamation-3540100/sqlite3.c")!.ExtractToFile(Path.Combine(dir, "sqlite3.c"), true);

    string[] defines = [
        "SQLITE_THREADSAFE=1", "SQLITE_ENABLE_FTS5", "SQLITE_ENABLE_RTREE",
        "SQLITE_ENABLE_COLUMN_METADATA", "SQLITE_ENABLE_DBSTAT_VTAB", "SQLITE_ENABLE_MATH_FUNCTIONS",
        "SQLITE_ENABLE_STAT4", "SQLITE_ENABLE_SESSION", "SQLITE_ENABLE_PREUPDATE_HOOK"
    ];
    void Compile(string tool, params string[] arguments) => Execute(tool, arguments, dir);

    if (rid.StartsWith("win-"))
    {
        Compile("cl", ["/nologo", "/c", "/O2", "/MT", "/Gy", "/Gw", "/utf-8",
            .. defines.Select(d => "/D" + d), "sqlite3.c"]);
        Compile("lib", "/nologo", "/OUT:sqlite3.lib", "sqlite3.obj");
        return;
    }

    string[] flags = ["-O2", "-fPIC", "-ffunction-sections", "-fdata-sections",
        .. defines.Select(d => "-D" + d), "-c", "sqlite3.c"];
    if (rid.StartsWith("osx-"))
    {
        Compile("clang", ["-mmacosx-version-min=11.0", .. flags]);
    }
    else if (rid.EndsWith("-arm"))
    {
        var triple = rid.Contains("musl") ? "armv7-alpine-linux-musleabihf" : "armv7-linux-gnueabihf";
        Compile("clang", ["--target=" + triple, "--sysroot=" + ArmRoot(rid), .. flags]);
    }
    else
    {
        var platform = rid.EndsWith("-x64") ? "linux/amd64" : "linux/arm64";
        bool musl = rid.Contains("musl");
        var setup = musl ? "apk add --no-cache build-base && " : "";
        Run("docker", ["run", "--rm", "--platform", platform, "-v", dir + ":/work", "-w", "/work",
            musl ? "alpine:3.23" : "gcc:11-bullseye", "sh", "-ec",
            setup + "cc \"$@\" && ar rcs libsqlite3.a sqlite3.o", "build", .. flags]);
        return;
    }
    Compile("ar", "rcs", "libsqlite3.a", "sqlite3.o");
}

// Build an ARMv7 sysroot under QEMU, then compile with the host's Clang.
static string ArmRoot(string rid)
{
    string root = Directory.CreateDirectory($"artifacts/sysroot/{rid}").FullName;
    bool musl = rid.Contains("musl");
    string image = musl ? "alpine:3.23" : "debian:bookworm-slim";
    string deps = musl ? "apk add --no-cache build-base zlib-dev zlib-static"
        : "apt-get update && apt-get install -y --no-install-recommends gcc libc6-dev zlib1g-dev";
    var id = Capture("docker", "create", "--platform", "linux/arm/v7", image, "sh", "-ec", deps).Trim();
    string tar = root + ".tar";
    try
    {
        Run("docker", "start", "-a", id);
        Run("docker", "export", "-o", tar, id);
        Run("sudo", "tar", "xf", tar, "-C", root, "usr", "lib", "etc");
        return root;
    }
    finally
    {
        Run("docker", "rm", "-f", id);
        File.Delete(tar);
    }
}

static void CheckPackage(string[] targets)
{
    string path = Directory.GetFiles("artifacts/package", "*.nupkg").Single();
    using var zip = ZipFile.OpenRead(path);
    var entries = zip.Entries.Where(e => e.FullName.StartsWith("archives/")).ToDictionary(e => e.FullName);
    if (entries.Count != targets.Length || zip.GetEntry("buildTransitive/Sdcb.SQLite.Static.targets") is null)
        throw new InvalidDataException($"Unexpected package layout in {path}.");

    foreach (string rid in targets)
    {
        string file = rid + "/" + ArchiveName(rid);
        using var stream = entries["archives/" + file].Open();
        byte[] data = File.ReadAllBytes("artifacts/native/" + file);
        if (!data.AsSpan().StartsWith("!<arch>\n"u8) || !SHA256.HashData(stream).SequenceEqual(SHA256.HashData(data)))
            throw new InvalidDataException($"Invalid or mismatched archive: {file}");
        Console.WriteLine($"{file} {data.Length} bytes");
    }
}

static void Test(string rid)
{
    bool windows = rid.StartsWith("win-");
    bool musl = rid.Contains("musl");
    bool arm = rid.EndsWith("-arm");
    string output = $"artifacts/app/{rid}";
    string app = Path.GetFullPath(output + (windows ? "/Smoke.exe" : "/Smoke"));
    // Different local builds may share the same NuGet version. Isolate restores by package content.
    using var package = File.OpenRead(Directory.GetFiles("artifacts/package", "*.nupkg").Single());
    string key = Convert.ToHexStringLower(SHA256.HashData(package))[..16];
    string root = musl && !arm ? "/work" : Directory.GetCurrentDirectory();
    List<string> publish = ["publish", "tests", "-c", "Release", "-r", rid, "-o", output,
        $"-p:RestorePackagesPath={root}/artifacts/packages/{key}"];
    if (arm)
    {
        Run("sudo", "apt-get", "update", "-qq");
        Run("sudo", "apt-get", "install", "-y", "--no-install-recommends", "binutils-arm-linux-gnueabihf");
        publish.AddRange(["-p:SysRoot=" + ArmRoot(rid), "-p:LinkerFlavor=lld",
            "-p:ObjCopyName=arm-linux-gnueabihf-objcopy"]);
    }
    if (musl)
        publish.AddRange(["-p:StaticExecutable=true", "-p:PositionIndependentExecutable=false"]);

    if (musl && !arm)
    {
        Run("docker", ["run", "--rm", "-v", Directory.GetCurrentDirectory() + ":/work", "-w", "/work",
            "mcr.microsoft.com/dotnet/sdk:10.0-alpine", "sh", "-ec",
            "apk add --no-cache clang build-base zlib-dev zlib-static && dotnet \"$@\"", "test", .. publish]);
    }
    else
    {
        Run("dotnet", publish.ToArray());
    }

    string deps = windows ? Capture("dumpbin", "/dependents", Path.GetRelativePath(".", app))
        : rid.StartsWith("osx-") ? Capture("otool", "-L", Path.GetRelativePath(".", app)) : Capture("readelf", "-d", app);
    Console.WriteLine(deps);
    if (deps.Contains("sqlite", StringComparison.OrdinalIgnoreCase))
        throw new InvalidDataException("Unexpected dynamic SQLite dependency.");
    if (musl && (deps.Contains("NEEDED") || Capture("readelf", "-l", app).Contains("INTERP")))
        throw new InvalidDataException("Expected a fully static musl executable.");

    if (rid == "linux-arm")
        Run("docker", "run", "--rm", "--platform", "linux/arm/v7", "-v",
            Path.GetFullPath(output) + ":/app:ro", "debian:bookworm-slim", "/app/Smoke");
    else
        Run(app);
}

static void Run(string tool, params string[] arguments) => Execute(tool, arguments);
static string Capture(string tool, params string[] arguments) => Execute(tool, arguments, capture: true);

static string Execute(string tool, string[] arguments, string directory = ".", bool capture = false)
{
    Console.WriteLine($"> {tool} {string.Join(' ', arguments)}");
    var info = new ProcessStartInfo(tool) { WorkingDirectory = directory, RedirectStandardOutput = capture };
    foreach (var arg in arguments) info.ArgumentList.Add(arg);
    using var process = Process.Start(info)!;
    string output = capture ? process.StandardOutput.ReadToEnd() : "";
    process.WaitForExit();
    if (process.ExitCode != 0)
        throw new InvalidOperationException($"{tool} exited with code {process.ExitCode}.\n{output}");
    return output;
}
