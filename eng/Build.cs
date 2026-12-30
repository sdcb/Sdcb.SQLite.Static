using System.Xml.Linq;
using System.Text.RegularExpressions;
using System.Diagnostics;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text.Json;

const string Usage = "dotnet eng/Build.cs native <rid> | pack [--from-ci] | check | test <rid> | upgrade <version>";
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
        case ["upgrade", var version]:
            await Upgrade(version);
            break;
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

static (string Version, string Year, string Hash) Source()
{
    var group = XDocument.Load("Sdcb.SQLite.Static.csproj").Root!.Element("PropertyGroup")!;
    return (group.Element("Version")!.Value, group.Element("SQLiteYear")!.Value, group.Element("SQLiteSha256")!.Value);
}

static async Task<(byte[] Source, string Hash)> Download(string version, string year, string? pinnedHash)
{
    Version v = Version.Parse(version);
    string name = $"sqlite-amalgamation-{v.Major}{v.Minor:D2}{v.Build:D2}00";
    using var client = new HttpClient();
    byte[] data = await client.GetByteArrayAsync($"https://sqlite.org/{year}/{name}.zip");
    string hash = Convert.ToHexStringLower(SHA256.HashData(data));
    if (pinnedHash != null && hash != pinnedHash)
        throw new InvalidDataException("SQLite archive SHA-256 mismatch.");
    using var zip = new ZipArchive(new MemoryStream(data));
    using var input = zip.Entries.Single(e => e.FullName == $"{name}/sqlite3.c").Open();
    using var source = new MemoryStream();
    await input.CopyToAsync(source);
    return (source.ToArray(), hash);
}

static async Task Upgrade(string version)
{
    if (!Regex.IsMatch(version, @"\A3\.(0|[1-9][0-9]?)\.(0|[1-9][0-9]?)\z"))
        throw new ArgumentException("Expected a canonical SQLite version such as 3.54.1.");
    var current = Source();
    if (Version.Parse(version) < Version.Parse(current.Version))
        throw new ArgumentException("Refusing to downgrade SQLite.");

    // Release logs retain official source hashes after a version leaves download.html.
    using var client = new HttpClient();
    string log = await client.GetStringAsync($"https://sqlite.org/releaselog/{version.Replace('.', '_')}.html");
    string year = Regex.Match(log, @"<title>SQLite Release " + Regex.Escape(version) + @" On ([0-9]{4})-").Groups[1].Value;
    string expected = Regex.Match(log, @"SHA3-256 for sqlite3\.c:\s*([0-9a-f]{64})\b").Groups[1].Value;
    if (year.Length != 4 || expected.Length != 64)
        throw new InvalidDataException("Missing official SQLite release date or source hash.");
    var download = await Download(version, year, null);
    if (!SHA3_256.IsSupported)
        throw new PlatformNotSupportedException("Run upgrade with SHA3-256 support (e.g. Linux with OpenSSL 3).");
    string actual = Convert.ToHexStringLower(SHA3_256.HashData(download.Source));
    if (expected != actual) throw new InvalidDataException("Official sqlite3.c SHA3-256 mismatch.");
    if (version == current.Version && download.Hash != current.Hash)
        throw new InvalidDataException("The archive changed for an already pinned version.");
    Console.WriteLine($"Verified sqlite3.c SHA3-256 {actual}\nArchive SHA-256 {download.Hash}");

    const string project = "Sdcb.SQLite.Static.csproj";
    var edits = new Dictionary<string, string>();
    void Replace(string file, string before, string after)
    {
        string text = edits.TryGetValue(file, out var pending) ? pending : File.ReadAllText(file);
        if (!text.Contains(before)) throw new InvalidDataException($"Expected '{before}' in {file}.");
        edits[file] = text.Replace(before, after);
    }
    Replace(project, $"<Version>{current.Version}</Version>", $"<Version>{version}</Version>");
    Replace(project, $"<SQLiteYear>{current.Year}</SQLiteYear>", $"<SQLiteYear>{year}</SQLiteYear>");
    Replace(project, $"<SQLiteSha256>{current.Hash}</SQLiteSha256>", $"<SQLiteSha256>{download.Hash}</SQLiteSha256>");
    Replace("README.md", $"Link SQLite {current.Version} ", $"Link SQLite {version} ");
    Replace("README.md", $"Include=\"Sdcb.SQLite.Static\" Version=\"{current.Version}\"",
        $"Include=\"Sdcb.SQLite.Static\" Version=\"{version}\"");
    foreach (var (file, text) in edits)
        if (text != File.ReadAllText(file)) File.WriteAllText(file, text);
    Console.WriteLine($"SQLite {version} verified. Review the diff before committing.");
}

static async Task BuildNative(string rid)
{
    var (version, year, hash) = Source();
    string dir = Directory.CreateDirectory($"artifacts/native/{rid}").FullName;
    var download = await Download(version, year, hash);
    await File.WriteAllBytesAsync(Path.Combine(dir, "sqlite3.c"), download.Source);

    string[] defines = [
        "SQLITE_THREADSAFE=1", "SQLITE_ENABLE_FTS5", "SQLITE_ENABLE_RTREE",
        "SQLITE_ENABLE_COLUMN_METADATA", "SQLITE_ENABLE_DBSTAT_VTAB", "SQLITE_ENABLE_MATH_FUNCTIONS",
        "SQLITE_ENABLE_STAT4", "SQLITE_ENABLE_SESSION", "SQLITE_ENABLE_PREUPDATE_HOOK"
    ];
    void Compile(string tool, params string[] arguments) => Execute(tool, arguments, dir);

    if (rid.StartsWith("win-"))
    {
        ConfigureMsvc(rid);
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
    string version = Source().Version;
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
        $"-p:SQLiteVersion={version}", $"-p:RestorePackagesPath={root}/artifacts/packages/{key}"];
    if (windows)
    {
        ConfigureMsvc(rid);
        publish.Add("-p:IlcUseEnvironmentalTools=true");
    }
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
            Path.GetFullPath(output) + ":/app:ro", "debian:bookworm-slim", "/app/Smoke", version);
    else
        Run(app, version);
}

// Keep the SDK on its host architecture, even when targeting 32-bit Windows.
static void ConfigureMsvc(string rid)
{
    string arch = rid["win-".Length..];
    if (Environment.GetEnvironmentVariable("VSCMD_ARG_TGT_ARCH") == arch) return;

    string vswhere = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86),
        @"Microsoft Visual Studio\Installer\vswhere.exe");
    string component = "Microsoft.VisualStudio.Component.VC.Tools." + (arch == "arm64" ? "ARM64" : "x86.x64");
    string vs = Capture(vswhere, "-latest", "-products", "*", "-requires", component, "-property", "installationPath").Trim();
    if (vs.Length == 0) throw new InvalidOperationException($"Install the MSVC tools for {arch}.");

    string host = System.Runtime.InteropServices.RuntimeInformation.OSArchitecture.ToString().ToLowerInvariant();
    string tools = Path.Combine(vs, "Common7", "Tools");
    var cmd = new ProcessStartInfo("cmd.exe",
        $"/d /c call VsDevCmd.bat -no_logo -host_arch={host} -arch={arch} && set")
        { WorkingDirectory = tools, RedirectStandardOutput = true };
    // Long developer PATHs can exceed cmd.exe's expansion limit inside VsDevCmd.
    string system = Environment.SystemDirectory;
    cmd.Environment["PATH"] = $"{system};{system}\\Wbem;{system}\\WindowsPowerShell\\v1.0;{Path.GetDirectoryName(system)}";
    using var process = Process.Start(cmd)!;
    string output = process.StandardOutput.ReadToEnd();
    process.WaitForExit();
    if (process.ExitCode != 0) throw new InvalidOperationException($"VsDevCmd failed for {arch}.");
    foreach (string line in output.Split('\n'))
    {
        var pair = line.TrimEnd('\r').Split('=', 2);
        if (pair.Length == 2 && pair[0].ToUpperInvariant() is "PATH" or "INCLUDE" or "LIB" or "LIBPATH")
        {
            if (pair[0].Equals("PATH", StringComparison.OrdinalIgnoreCase))
            {
                // Preserve the current SDK host ahead of any x86 tools added by Visual Studio.
                var dotnet = Environment.GetEnvironmentVariable("DOTNET_HOST_PATH")
                    ?? Capture("where.exe", "dotnet.exe").Split('\n')[0].Trim();
                pair[1] = Path.GetDirectoryName(dotnet) + ";" + pair[1];
            }
            Environment.SetEnvironmentVariable(pair[0], pair[1]);
        }
    }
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
