using System.Diagnostics;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using System.Xml.Linq;

// Read-only preflight. Publishing credentials and write operations stay in publish.yml.
const string Id = "Sdcb.SQLite.Static";
const string Repository = "sdcb/Sdcb.SQLite.Static";
string version = XDocument.Load(Id + ".csproj").Root!.Element("PropertyGroup")!.Element("Version")!.Value;
string file = $"{Id}.{version}.nupkg";
var targets = JsonNode.Parse(File.ReadAllText("eng/matrix.json"))!["include"]!.AsArray();
var required = new List<string> { "matrix", "pack" };
var archives = new HashSet<string>();
foreach (var target in targets)
{
    string rid = Text(target!, "rid");
    string suffix = $"({rid}, {target!["os"]}, {target["arch"]})";
    required.Add("native " + suffix);
    required.Add("smoke " + suffix);
    archives.Add($"archives/{rid}/" + (rid.StartsWith("win-") ? "sqlite3.lib" : "libsqlite3.a"));
}

if (args is ["self-test", var commit])
{
    SelfTest(commit);
    return;
}
if (args is not ["prepare", var tag, var sha])
    throw new ArgumentException("Usage: dotnet eng/Release.cs prepare <tag> <commit> | self-test <commit>");
ValidateTag(tag, sha);
string query = $"actions/workflows/build.yml/runs?branch=main&event=push&status=success&head_sha={sha}&per_page=100";
var runs = Api(query)["workflow_runs"]!.AsArray();
foreach (var run in runs)
{
    if (!Eligible(run!, sha)) continue;
    string id = Text(run!, "id");
    var jobs = Api($"actions/runs/{id}/jobs?filter=latest&per_page=100")["jobs"]!.AsArray();
    if (!Complete(jobs)) continue;
    var candidates = Api($"actions/runs/{id}/artifacts?name=package&per_page=100")["artifacts"]!.AsArray();
    if (candidates.Count != 1) continue;
    var artifact = candidates.Single()!;
    if (artifact["expired"]!.GetValue<bool>()) continue;
    var origin = artifact["workflow_run"]!;
    Require(Text(origin, "id") == id && Text(origin, "head_sha") == sha &&
        Text(origin, "head_branch") == "main" && Text(artifact, "name") == "package", "Wrong artifact origin.");
    Console.WriteLine($"Using https://github.com/{Repository}/actions/runs/{id}");
    byte[] zip = Get($"actions/artifacts/{artifact["id"]}/zip");
    byte[] package = Unwrap(zip, Text(artifact, "digest"));
    Inspect(package, sha);
    // A retry may follow a successful NuGet upload and a failed GitHub Release.
    bool published = await AlreadyPublished(package);
    string dir = "artifacts/release";
    Directory.CreateDirectory(dir);
    if (Directory.EnumerateFileSystemEntries(dir).Any())
        throw new IOException($"Use an empty output directory: {dir}");
    File.WriteAllBytes(Path.Combine(dir, file), package);
    string line = $"{Hash(package)}  {file}\n";
    File.WriteAllText(Path.Combine(dir, file + ".sha256"), line);
    Console.Write(line);
    if (Environment.GetEnvironmentVariable("GITHUB_OUTPUT") is { Length: > 0 } output)
        File.AppendAllText(output, $"published={(published ? "true" : "false")}\n");
    return;
}
throw new InvalidOperationException($"No complete green main push with a live package for {sha}. Check CI and artifact retention.");

void ValidateTag(string tag, string sha)
{
    Require(Regex.IsMatch(tag, @"\Av(0|[1-9][0-9]*)\.(0|[1-9][0-9]*)\.(0|[1-9][0-9]*)\z")
        && tag == "v" + version, $"Expected v{version}, got {tag}.");
    Require(Regex.IsMatch(sha, @"\A[0-9a-f]{40}\z"), "Expected a full commit SHA.");
}

static bool Eligible(JsonNode run, string sha) =>
    Text(run, "path") == ".github/workflows/build.yml" && Text(run, "event") == "push" &&
    Text(run, "head_branch") == "main" && Text(run, "head_sha") == sha &&
    Text(run, "status") == "completed" && Text(run, "conclusion") == "success" &&
    run["head_repository"]?["full_name"]?.ToString() == Repository;

bool Complete(JsonArray jobs) => required.All(name =>
    jobs.Any(job => Text(job!, "name") == name && Text(job!, "conclusion") == "success"));

byte[] Unwrap(byte[] bytes, string digest)
{
    Require(digest == "sha256:" + Hash(bytes), "GitHub artifact SHA-256 mismatch.");
    using var zip = new ZipArchive(new MemoryStream(bytes));
    Require(zip.Entries.Count == 1 && zip.Entries[0].FullName == file, "Unexpected package filename or count.");
    using var stream = zip.Entries[0].Open();
    using var data = new MemoryStream();
    stream.CopyTo(data);
    return data.ToArray();
}

void Inspect(byte[] bytes, string sha)
{
    using var zip = new ZipArchive(new MemoryStream(bytes));
    var entries = zip.Entries.ToDictionary(e => e.FullName);
    Require(archives.SetEquals(entries.Keys.Where(n => n.StartsWith("archives/"))) &&
        entries.ContainsKey("buildTransitive/" + Id + ".targets"), "Incomplete package layout.");
    using var spec = zip.Entries.Single(e => e.FullName.EndsWith(".nuspec")).Open();
    XElement root = XDocument.Load(spec).Root!;
    XNamespace ns = root.Name.Namespace;
    var metadata = root.Elements(ns + "metadata").Single();
    Require(metadata.Elements(ns + "id").Single().Value == Id, "NuGet package ID mismatch.");
    Require(metadata.Elements(ns + "version").Single().Value == version, "NuGet package version mismatch.");
    var repository = metadata.Elements(ns + "repository").Single();
    Require((string?)repository.Attribute("commit") == sha &&
        (string?)repository.Attribute("url") == "https://github.com/" + Repository, "NuGet source mismatch.");
}

async Task<bool> AlreadyPublished(byte[] package)
{
    using var client = new HttpClient();
    string name = Id.ToLowerInvariant();
    using var response = await client.GetAsync($"https://api.nuget.org/v3-flatcontainer/{name}/{version}/{file.ToLowerInvariant()}");
    if (response.StatusCode == System.Net.HttpStatusCode.NotFound) return false;
    response.EnsureSuccessStatusCode();
    ComparePublished(package, await response.Content.ReadAsByteArrayAsync());
    Console.WriteLine("The same package is already available on NuGet.org.");
    return true;
}

static void ComparePublished(byte[] original, byte[] published)
{
    // NuGet.org adds a repository signature. All original file contents must still match.
    using var source = new ZipArchive(new MemoryStream(original));
    using var signed = new ZipArchive(new MemoryStream(published));
    var entries = signed.Entries.Where(e => e.FullName != ".signature.p7s").ToDictionary(e => e.FullName);
    Require(entries.Count == source.Entries.Count, "NuGet.org file list differs.");
    foreach (var entry in source.Entries)
    {
        Require(entries.ContainsKey(entry.FullName), $"Missing published file {entry.FullName}.");
        using var left = entry.Open();
        using var right = entries[entry.FullName].Open();
        Require(SHA256.HashData(left).SequenceEqual(SHA256.HashData(right)), $"Published file differs: {entry.FullName}");
    }
}

static string Hash(byte[] data) => Convert.ToHexStringLower(SHA256.HashData(data));
static string Text(JsonNode node, string name) => node[name]?.ToString() ?? "";
static void Require(bool ok, string error)
{
    if (!ok) throw new InvalidDataException(error);
}

static JsonNode Api(string path) => JsonNode.Parse(Get(path))!;
static byte[] Get(string path)
{
    var info = new ProcessStartInfo("gh") { RedirectStandardOutput = true };
    info.ArgumentList.Add("api");
    info.ArgumentList.Add($"repos/{Repository}/{path}");
    using var process = Process.Start(info)!;
    using var data = new MemoryStream();
    process.StandardOutput.BaseStream.CopyTo(data);
    process.WaitForExit();
    if (process.ExitCode != 0) throw new IOException($"GitHub API failed for {path}.");
    return data.ToArray();
}

void SelfTest(string commit)
{
    string tag = "v" + version;
    string other = (commit[0] == '0' ? "1" : "0") + commit[1..];
    ValidateTag(tag, commit);
    foreach (string bad in new[] { version, tag + "-rc.1", tag + ".0", "v0.0.0", tag + "\n", "main" })
        Reject(bad, () => ValidateTag(bad, commit));
    Reject("short SHA", () => ValidateTag(tag, commit[..7]));

    var run = new JsonObject {
        ["path"] = ".github/workflows/build.yml", ["head_branch"] = "main", ["event"] = "push",
        ["head_sha"] = commit, ["status"] = "completed", ["conclusion"] = "success",
        ["head_repository"] = new JsonObject { ["full_name"] = Repository }
    };
    Require(Eligible(run, commit), "Expected eligible main CI.");
    foreach (var key in run.Select(p => p.Key).ToArray())
    {
        var wrong = run.DeepClone();
        wrong.AsObject().Remove(key);
        Require(!Eligible(wrong, commit), "Missing validation: " + key);
    }
    JsonArray jobs = new();
    foreach (var name in required)
        jobs.Add((JsonNode)new JsonObject { ["name"] = name, ["conclusion"] = "success" });
    Require(Complete(jobs), "Expected complete matrix.");
    jobs[0]!["conclusion"] = "skipped";
    Require(!Complete(jobs), "Skipped job accepted.");
    jobs[0]!["conclusion"] = "success";
    jobs.RemoveAt(jobs.Count - 1);
    Require(!Complete(jobs), "Missing RID accepted.");

    byte[] package = File.ReadAllBytes("artifacts/package/" + file);
    Inspect(package, commit);
    using var signed = new MemoryStream();
    signed.Write(package);
    using (var zip = new ZipArchive(signed, ZipArchiveMode.Update, true))
        zip.CreateEntry(".signature.p7s");
    ComparePublished(package, signed.ToArray());
    Reject("wrong package SHA", () => Inspect(package, other));
    foreach (string field in new[] { "id", "version", "repository" })
    {
        using var buffer = new MemoryStream();
        buffer.Write(package);
        using (var zip = new ZipArchive(buffer, ZipArchiveMode.Update, true))
        {
            var entry = zip.Entries.Single(e => e.FullName.EndsWith(".nuspec"));
            using var stream = entry.Open();
            var xml = XDocument.Load(stream);
            xml.Descendants().Single(e => e.Name.LocalName == field).ReplaceWith(new XElement(xml.Root!.Name.Namespace + field, "wrong"));
            stream.SetLength(0);
            stream.Position = 0;
            xml.Save(stream);
        }
        Reject("published content mismatch", () => ComparePublished(package, buffer.ToArray()));
        Reject("bad nuspec " + field, () => Inspect(buffer.ToArray(), commit));
    }
    using var outer = new MemoryStream();
    using (var zip = new ZipArchive(outer, ZipArchiveMode.Create, true))
    using (var stream = zip.CreateEntry(file, CompressionLevel.NoCompression).Open())
        stream.Write(package);
    byte[] data = outer.ToArray();
    string digest = "sha256:" + Hash(data);
    Require(Unwrap(data, digest).SequenceEqual(package), "Package bytes changed.");
    data[100] ^= 1;
    Reject("corrupt artifact", () => Unwrap(data, digest));
    Console.WriteLine("PASS tag, CI eligibility, full matrix, artifact integrity and NuGet metadata.");
}

static void Reject(string name, Action test)
{
    try { test(); }
    catch (InvalidDataException) { return; }
    throw new Exception("Unexpected acceptance: " + name);
}
