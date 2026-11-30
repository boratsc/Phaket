using System.Net.Http.Headers;
using System.Runtime.InteropServices;
using Phaket.Core.Omrl;
using System.Security.Cryptography;
using System.Text.Json;
using System.IO.Compression;

namespace Phaket.Core.Tools;

/// <summary>Downloads verified upstream command-line tools into versioned application-data folders.</summary>
public sealed class ToolProvider
{
    private const long MaxDownload = 64L * 1024 * 1024;
    private static readonly SemaphoreSlim Gate = new(1, 1);
    private readonly HttpClient http;
    private readonly string root;

    public ToolProvider(string? root = null, HttpClient? httpClient = null)
    {
        this.root = root ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "phaket", "tools");
        http = httpClient ?? new HttpClient { Timeout = TimeSpan.FromMinutes(2) };
        if (!http.DefaultRequestHeaders.UserAgent.Any()) http.DefaultRequestHeaders.UserAgent.Add(new ProductInfoHeaderValue("Phaket", "0.1.0"));
    }

    public async Task<IReadOnlyList<string>> ListReleasesAsync(string tool, CancellationToken ct = default)
    {
        if (tool is not ("legendary" or "depotdownloader" or "aurelia")) throw new ArgumentException("Unknown tool", nameof(tool));
        string repo = Repo(tool);
        using var response = await http.GetAsync($"https://api.github.com/repos/{repo}/releases", ct);
        response.EnsureSuccessStatusCode();
        using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync(ct));
        return json.RootElement.EnumerateArray().Select(r => r.TryGetProperty("tag_name", out var tag) ? tag.GetString() : null)
            .Where(tag => !string.IsNullOrWhiteSpace(tag)).Select(tag => tag!).ToArray();
    }

    public async Task<string> EnsureAsync(string tool, string? pinnedVersion = null, bool forceRefresh = false, CancellationToken ct = default)
    {
        if (tool is not ("legendary" or "depotdownloader" or "aurelia")) throw new ArgumentException("Unknown tool", nameof(tool));
        await Gate.WaitAsync(ct);
        try
        {
            string toolRoot = Path.Combine(root, tool);
            string? Existing(string version) { var exe = Executable(tool, version); return File.Exists(exe) ? exe : null; }
            string Executable(string name, string version) => ExecutablePath(toolRoot, name, version);
            if (pinnedVersion != null && !forceRefresh && Existing(pinnedVersion) is { } pinned) return pinned;
            var installed = Directory.Exists(toolRoot) ? Directory.GetDirectories(toolRoot).OrderByDescending(Directory.GetCreationTimeUtc).Select(Path.GetFileName).Where(v => v != null).Select(v => (Version: v!, Path: Existing(v!))).Where(x => x.Path != null).ToArray() : [];
            string cache = Path.Combine(toolRoot, ".updatecheck");
            if (pinnedVersion == null && installed.Length > 0 && !forceRefresh && DateTimeOffset.TryParse(File.Exists(cache) ? File.ReadAllText(cache) : "", out var checkedAt) && DateTimeOffset.UtcNow - checkedAt < TimeSpan.FromHours(24)) return installed[0].Path!;
            JsonDocument json;
            try
            {
                using var response = await http.GetAsync($"https://api.github.com/repos/{Repo(tool)}/releases", ct); response.EnsureSuccessStatusCode();
                json = JsonDocument.Parse(await response.Content.ReadAsStringAsync(ct));
            }
            catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException)
            {
                if (installed.Length > 0 && pinnedVersion == null) return installed[0].Path!;
                throw new PhaketException("TOOL_OFFLINE");
            }
            using (json)
            {
                if (RuntimeInformation.ProcessArchitecture is not (Architecture.X64 or Architecture.Arm64)) throw new PhaketException("TOOL_DOWNLOAD_FAILED");
                string rid = (OperatingSystem.IsWindows() ? "win" : "linux") + "-" + (RuntimeInformation.ProcessArchitecture == Architecture.Arm64 ? "arm64" : "x64");
                // Upstream names its archives DepotDownloader-windows|linux-<arch>.zip; the
                // inner binary is native, not the framework-dependent DepotDownloader.dll.
                string assetName = tool switch
                {
                    "legendary" => (OperatingSystem.IsWindows() ? RuntimeInformation.ProcessArchitecture == Architecture.Arm64 ? "legendary_windows_arm64.exe" : "legendary_windows_x64.exe" : RuntimeInformation.ProcessArchitecture == Architecture.Arm64 ? "legendary_linux_arm64" : "legendary_linux_x64"),
                    // PAK-137: Aurelia's release assets are bare binaries, x86_64/arm64, no archive.
                    "aurelia" => $"aurelia_{(OperatingSystem.IsWindows() ? "windows" : "linux")}_{(RuntimeInformation.ProcessArchitecture == Architecture.Arm64 ? "arm64" : "x86_64")}" + (OperatingSystem.IsWindows() ? ".exe" : ""),
                    _ => $"DepotDownloader-{(OperatingSystem.IsWindows() ? "windows" : "linux")}-{(RuntimeInformation.ProcessArchitecture == Architecture.Arm64 ? "arm64" : "x64")}.zip"
                };
                var candidates = json.RootElement.EnumerateArray().SelectMany(r => r.GetProperty("assets").EnumerateArray().Where(a => a.GetProperty("name").GetString() == assetName).Select(a => (Version: r.GetProperty("tag_name").GetString()!, Url: a.GetProperty("browser_download_url").GetString(), Digest: a.TryGetProperty("digest", out var d) ? d.GetString() : null, Assets: r.GetProperty("assets").EnumerateArray().Select(s => s.Clone()).ToArray())));
                var releases = candidates.Where(x => pinnedVersion == null || x.Version == pinnedVersion);
                (string Version,string Url,string? Digest) release = default;
                string? expected = null;
                foreach (var candidate in releases)
                {
                    // PAK-153: only a version whose hash ships with this client is installed. A digest
                    // from the release page comes from the same source as the binary (TOFU), and an
                    // unpinned "latest" would update itself to a build nobody reviewed.
                    string? digest;
                    lock (PinnedHashes) digest = PinnedHashes.TryGetValue((tool, candidate.Version, rid), out var hash) ? hash : null;
                    if (string.IsNullOrEmpty(digest)) continue;
                    release = (candidate.Version, candidate.Url!, digest); expected = digest; break;
                }
                if (release.Url is null) throw new PhaketException(pinnedVersion != null ? "TOOL_UNVERIFIED_VERSION" : "TOOL_VERIFICATION_FAILED");
                var old = installed.FirstOrDefault(x => x.Version == release.Version).Path;
                if (old != null && !forceRefresh) { Directory.CreateDirectory(toolRoot); await File.WriteAllTextAsync(cache, DateTimeOffset.UtcNow.ToString("O"), ct); return old; }
                byte[] bytes;
                try
                {
                    using var response = await http.GetAsync(release.Url, HttpCompletionOption.ResponseHeadersRead, ct);
                    response.EnsureSuccessStatusCode();
                    await using var input = await response.Content.ReadAsStreamAsync(ct);
                    using var output = new MemoryStream();
                    var chunk = new byte[81920];
                    while (true)
                    {
                        int count = await input.ReadAsync(chunk, ct);
                        if (count == 0) break;
                        if (output.Length + count > MaxDownload) throw new PhaketException("TOOL_DOWNLOAD_FAILED");
                        await output.WriteAsync(chunk.AsMemory(0, count), ct);
                    }
                    bytes = output.ToArray();
                }
                catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException) { if (installed.Length > 0 && pinnedVersion == null) return installed[0].Path!; throw new PhaketException("TOOL_OFFLINE"); }
                if (bytes.Length == 0) throw new PhaketException("TOOL_DOWNLOAD_FAILED");
                try { if (expected == null || expected.Length != 64 || !CryptographicOperations.FixedTimeEquals(Convert.FromHexString(expected), SHA256.HashData(bytes))) throw new PhaketException("TOOL_VERIFICATION_FAILED"); }
                catch (FormatException) { throw new PhaketException("TOOL_VERIFICATION_FAILED"); }
                string destination = Path.Combine(toolRoot, release.Version!); string executable = Executable(tool, release.Version!);
                // The version is a remote tag: never let it address anything outside the tool root.
                if (release.Version!.IndexOfAny(['/', '\\']) >= 0 || release.Version.Contains("..", StringComparison.Ordinal))
                    throw new PhaketException("TOOL_VERIFICATION_FAILED");
                Directory.CreateDirectory(toolRoot); string staging = Path.Combine(toolRoot, ".stage-" + Guid.NewGuid().ToString("N")); Directory.CreateDirectory(staging);
                 try { if (tool is "legendary" or "aurelia") { var staged = Path.Combine(staging, Path.GetFileName(executable)); await File.WriteAllBytesAsync(staged, bytes, ct); if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(staged, UnixFileMode.UserRead|UnixFileMode.UserWrite|UnixFileMode.UserExecute|UnixFileMode.GroupRead|UnixFileMode.GroupExecute|UnixFileMode.OtherRead|UnixFileMode.OtherExecute); } else { try { Extract(bytes, staging); } catch (InvalidDataException) { throw new PhaketException("TOOL_VERIFICATION_FAILED"); } }
                    var stagedExe = Path.Combine(staging, Path.GetFileName(executable));
                    if (!File.Exists(stagedExe)) throw new PhaketException("TOOL_VERIFICATION_FAILED");
                    // The archive is native and loses its mode when written; without +x it cannot run.
                    if (tool == "depotdownloader" && !OperatingSystem.IsWindows()) File.SetUnixFileMode(stagedExe, UnixFileMode.UserRead|UnixFileMode.UserWrite|UnixFileMode.UserExecute|UnixFileMode.GroupRead|UnixFileMode.GroupExecute|UnixFileMode.OtherRead|UnixFileMode.OtherExecute);
                    if (!Directory.Exists(destination)) Directory.Move(staging, destination);
                    // An interrupted earlier run can leave the version folder without its
                    // binary; replace it instead of returning a path that does not exist.
                    if (!File.Exists(executable)) { if (Directory.Exists(destination)) Directory.Delete(destination, true); Directory.Move(staging, destination); }
                    if (!File.Exists(executable)) throw new PhaketException("TOOL_VERIFICATION_FAILED"); }
                finally { if (Directory.Exists(staging)) Directory.Delete(staging, true); }
                await File.WriteAllTextAsync(cache, DateTimeOffset.UtcNow.ToString("O"), ct); return executable;
            }
        }
        finally { Gate.Release(); }
    }

    // The binary inside a versioned folder, without touching the network.
    public string? ResolveInstalled(string tool)
    {
        if (tool is not ("legendary" or "depotdownloader" or "aurelia")) throw new ArgumentException("Unknown tool", nameof(tool));
        string toolRoot = Path.Combine(root, tool);
        if (!Directory.Exists(toolRoot)) return null;
        try
        {
            return Directory.GetDirectories(toolRoot)
                .Where(dir => !Path.GetFileName(dir).StartsWith('.'))
                .OrderByDescending(Directory.GetCreationTimeUtc)
                .Select(dir => ExecutablePath(toolRoot, tool, Path.GetFileName(dir)))
                .FirstOrDefault(File.Exists);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return null; }
    }

    private static string ExecutablePath(string toolRoot, string tool, string version) =>
        Path.Combine(toolRoot, version, ToolBinary(tool));

    // The binary name inside a versioned tool folder.
    private static string ToolBinary(string tool) => tool switch
    {
        "legendary" => OperatingSystem.IsWindows()
            ? RuntimeInformation.ProcessArchitecture == Architecture.Arm64 ? "legendary_windows_arm64.exe" : "legendary_windows_x64.exe"
            : RuntimeInformation.ProcessArchitecture == Architecture.Arm64 ? "legendary_linux_arm64" : "legendary_linux_x64",
        "aurelia" => $"aurelia_{(OperatingSystem.IsWindows() ? "windows" : "linux")}_{(RuntimeInformation.ProcessArchitecture == Architecture.Arm64 ? "arm64" : "x86_64")}" + (OperatingSystem.IsWindows() ? ".exe" : ""),
        _ => OperatingSystem.IsWindows() ? "DepotDownloader.exe" : "DepotDownloader"
    };

    private static string Repo(string tool) => tool switch
    {
        "legendary" => "legendary-gl/legendary",
        "aurelia" => "Drackrath/Aurelia",
        _ => "SteamRE/DepotDownloader"
    };

    // One line of a sha256sum file: "<sha256>  <file>" ('*' marks binary mode). The hex is checked
    // here so a bogus file cannot reach the comparison as garbage.
    private static string? DigestFromSums(string sums, string assetName) =>
        sums.Split('\n').Select(line => line.Trim().Split(' ', StringSplitOptions.RemoveEmptyEntries))
            .Where(parts => parts.Length == 2 && parts[1].TrimStart('*') == assetName && parts[0].Length == 64 && parts[0].All(Uri.IsHexDigit))
            .Select(parts => parts[0]).FirstOrDefault();

    private static void Extract(byte[] bytes, string target)
    {
        using var archive = new ZipArchive(new MemoryStream(bytes), ZipArchiveMode.Read);
        if (archive.Entries.Count > 2048 || archive.Entries.Sum(e => e.Length) > 256L * 1024 * 1024) throw new PhaketException("TOOL_VERIFICATION_FAILED"); // "Archive limits exceeded");
        foreach (var entry in archive.Entries)
        {
            if ((entry.ExternalAttributes >> 16 & 0xF000) == 0xA000) throw new PhaketException("TOOL_VERIFICATION_FAILED"); // "Symbolic links are not allowed");
            var name = entry.FullName.Replace('\\', '/');
            if (name.StartsWith('/') || name.Split('/').Any(s => s == "..")) throw new PhaketException("TOOL_VERIFICATION_FAILED"); // "Unsafe archive path");
            var path = Path.GetFullPath(Path.Combine(target, name));
            if (!path.StartsWith(Path.GetFullPath(target) + Path.DirectorySeparatorChar, OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal)) continue;
            if (name.EndsWith('/')) { Directory.CreateDirectory(path); continue; }
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            using var input = entry.Open(); using var output = File.Create(path); input.CopyTo(output);
        }
    }

    // The reviewed builds (tool, release tag, rid) → SHA-256 of the release asset. legendary and
    // aurelia hashes were read from the GitHub release digests on 2026-11-30 and cross-checked against
    // the legendary binary already installed on the dev machine. A new version ships here first.
    // Test hook: a fixture release is "reviewed" for this process (every tool, the host rid).
    internal static void PinForTests(string version, string sha256)
    {
        string rid = (OperatingSystem.IsWindows() ? "win" : "linux") + "-" + (RuntimeInformation.ProcessArchitecture == Architecture.Arm64 ? "arm64" : "x64");
        lock (PinnedHashes)
            foreach (var tool in new[] { "depotdownloader", "legendary", "aurelia" }) PinnedHashes[(tool, version, rid)] = sha256;
    }

    internal static readonly Dictionary<(string Tool, string Version, string Rid), string> PinnedHashes = new()
    {
        [("depotdownloader", "DepotDownloader_3.4.0", "linux-x64")] = "a999dec66b4850fc961bd50366696d23c2d0fad7b18790e6a5647b2f19097a53",
        [("depotdownloader", "DepotDownloader_3.4.0", "win-x64")] = "41c9e9f0df54b3ad02e67a11726756e5c73283bd7c2e1b04acfa5ae4c2ed3767",
        [("depotdownloader", "DepotDownloader_3.4.0", "linux-arm64")] = "d9fb612ccebc1db8eeea3b4045d2221ec70431381393ce908fb72f01d4f9c812",
        [("depotdownloader", "DepotDownloader_3.4.0", "win-arm64")] = "1449ba47775e9974036e615bedf00d72bef747cc5b93a78048ed4e0b2c63b2b3",
        [("legendary", "0.21.1", "linux-x64")] = "dbed33bbe96031e65858233e4badf0a1d401bb6cb0cc995d1237cf3a0c826a45",
        [("legendary", "0.21.1", "linux-arm64")] = "e901cb52ada10d5cef6ffb2a0985099958124457bfb455a571023d1e042143d9",
        [("legendary", "0.21.1", "win-x64")] = "6be77857dc0a6dd33ea7442ce8b5291944ec6da53757f81ca95b57ce794baf5b",
        [("legendary", "0.21.1", "win-arm64")] = "5ca178d75713cb92ee24daa5df1905c75f05b8b403383669ca7aa32a5809fba3",
        [("aurelia", "v0.4.0", "linux-x64")] = "d9c5c3a7b66ac2090038973697b3e6069c0fbe3e16607f87191900d7b3e2dc4a",
        [("aurelia", "v0.4.0", "linux-arm64")] = "467f18a3767c88cb2c9254d8c1d53d39ae99db1b316c77b0e01a38e49ca2c4b3",
        [("aurelia", "v0.4.0", "win-x64")] = "29876d4c307075ff5b5930f69186d63b0be8472fa03c02096be2864ec022fab7",
        [("aurelia", "v0.4.0", "win-arm64")] = "0da8698cd2e91c25bef773a5658976550bf0dfdf45a0062dc2e3398649f5849d",
    };
}
