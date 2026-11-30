using System.Collections.Immutable;
using System.Text.Json;
using System.Text.Json.Serialization;
using Phaket.Core.Launch;
using Phaket.Core.Omrl;

namespace Phaket.Core.Omrl;

// Declarative loader layout: differences between games are data, never Core code.
public sealed record LoaderLayout(string Id, string Variant, IReadOnlyList<string> EntryFiles);

// The game's own version read from its files (Unity: the bundle version inside globalgamemanagers).
// The match is a candidate only: it names the manifest to fetch, and the fetched tree must equal
// the installation before anything trusts it.
public sealed record VersionProbe(string File, string Pattern);

// PAK-157: the mod loader build a game installs per architecture: pinned URL and SHA-256, the
// version the recipe names, the numeric version `requires.loaders` ranges match, and how many
// archive folders wrap the files.
public sealed record LoaderArtifact(string Arch, string Version, string Url, string Sha256, int StripComponents = 0,
    string? RequirementVersion = null);

// PAK-157: what a modded launch needs on one OS (BepInEx doorstop env, a Wine DLL override), with
// "{profile}" standing for the modded tree. Separate from launchRequirements, which shape vanilla.
public sealed record LoaderLaunchRequirement(string Kind, string Name, string Value);

// Mod-source identity per game (spec: sources in the definition, never Core code).
// Thunderstore is the community slug; Nexus keeps the domain name and numeric game id
// so no consumer has to translate one into the other.
public sealed record NexusSource(string Domain, int GameId);
public sealed record GameSources(string? Thunderstore = null, NexusSource? Nexus = null);

// Launch requirements are DATA with provenance, never code or a shell string.
// Kind mirrors Launch.LaunchRequirement: "dll-override" | "env" | "game-arg".
// Status: "required" | "recommended" | "optional". Os null/empty = every system.
public sealed record GameLaunchRequirement(
    string Kind, string Name, string Value, string Status,
    IReadOnlyList<string>? Os = null, string? Source = null, string? ObservedAt = null);

// What lives at each declared save path per OS, when it is not the profile folder itself
// (Unity: ~/.config/unity3d/<company>/<game>). A path without an entry here holds saves only
// on Windows; an empty per-OS list means "not on this system", so nothing is seeded there.
public sealed record SaveLocationsByOs(IReadOnlyDictionary<string, IReadOnlyList<string>>? Os = null)
{
    public IReadOnlyList<string>? For(string os) => Os?.GetValueOrDefault(os);
}

// Minimal declarative game definition (spec §6.3). Full schema: game-definition/v0alpha1.
public sealed record GameDefinition(
    string Slug,
    IReadOnlyList<string> WritableAreas,
    IReadOnlyDictionary<string, string>? StoreIds = null,
    IReadOnlyList<LoaderLayout>? LoaderLayouts = null,
    string? DetectionStrategy = null,
    IReadOnlyDictionary<string, string>? Title = null,
    string? MainExecutable = null,
    IReadOnlyList<GameLaunchRequirement>? LaunchRequirements = null,
    // Operating systems the shipped game binary actually runs on. Null = every
    // system the definition is used on. Among Us ships a Windows-only executable,
    // so under Proton on Linux its depot artifact is still "windows".
    IReadOnlyList<string>? Platforms = null,
    // Architecture a fresh sandbox/install is assumed to be when nothing was probed
    // or chosen: the CURRENT retail build, so the default loader pack matches it.
    string? DefaultArch = null,
    // Where the game's mods come from (Thunderstore community, Nexus identity).
    GameSources? Sources = null,
    // PAK-141: save locations back up before a recipe writes. A "profile://" entry is
    // relative to the user's profile root (a store prefix such as "steam/" belongs in
    // the definition); anything else is an absolute path. Empty = no save backup.
    IReadOnlyList<string>? SavePaths = null,
    // PAK-146 (model B): per OS, whether a package can keep its saves beside itself.
    // Absent = unknown, and an unknown package is never declared parallel with vanilla.
    SavesIsolation? SavesIsolation = null,
    // Where the GAME really keeps saves per OS (Linux: ~/.config/unity3d/...), separate from
    // SavePaths, which is Phaket's own copy under the profile. Null = the game is Windows-only.
    SaveLocationsByOs? SaveLocations = null,
    // PAK-146 C: optional future live-verified override. Omission stays conservative.
    ParallelLaunch? ParallelLaunch = null,
    // Per OS, the game's own binary when the store ships a native build for it (Valheim on
    // Linux: valheim.x86_64; DepotDownloader fetches the depot of the host system).
    IReadOnlyDictionary<string, string>? NativeExecutables = null,
    // Per OS, the loader's start script inside a modded tree (BepInEx on Linux preloads its
    // doorstop through start_game_bepinex.sh; starting the binary directly loads no mods).
    IReadOnlyDictionary<string, string>? LoaderLaunchers = null,
    // Per store, the depot holding the game's own files (Steam: Among Us 945361, Valheim 892971).
    IReadOnlyDictionary<string, string>? StoreDepots = null,
    IReadOnlyList<LoaderArtifact>? Loaders = null,
    IReadOnlyDictionary<string, IReadOnlyList<LoaderLaunchRequirement>>? LoaderRequirements = null,
    // Whether the game's catalog may ship full game packages (SusModder for Among Us), not only DLLs.
    bool FullGamePackages = false,
    // Per store, other ids the same game is listed under (an Epic catalog item id beside its app name).
    IReadOnlyDictionary<string, IReadOnlyList<string>>? StoreAliases = null,
    VersionProbe? VersionProbe = null,
    // Where the game's Epic manifests are published per version ("<epic app>_<version>.manifest").
    string? EpicManifestMirror = null)
{
    // The version the files under root name, or null when the probe finds none (PAK-154 Epic pin).
    public string? ProbeVersion(string root)
    {
        if (VersionProbe is null) return null;
        try
        {
            var path = PathBoundary.Resolve(root, VersionProbe.File);
            if (!File.Exists(path)) return null;
            var regex = new System.Text.RegularExpressions.Regex(VersionProbe.Pattern, System.Text.RegularExpressions.RegexOptions.CultureInvariant,
                TimeSpan.FromSeconds(2));
            var chunk = new System.Text.StringBuilder();
            foreach (var b in File.ReadAllBytes(path))
            {
                if (b is >= 32 and <= 126) { chunk.Append((char)b); continue; }
                if (chunk.Length >= 4 && regex.Match(chunk.ToString()) is { Success: true } match) return match.Groups[1].Value;
                chunk.Clear();
            }
            return chunk.Length >= 4 && regex.Match(chunk.ToString()) is { Success: true } last ? last.Groups[1].Value : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or PhaketException or ArgumentException
            or System.Text.RegularExpressions.RegexMatchTimeoutException) { return null; }
    }

    // The Epic manifest file of one version: "<epic app id>_<version>.manifest".
    public string? EpicManifestFor(string? version) =>
        version is { Length: > 0 } && StoreIds?.GetValueOrDefault("epic") is { Length: > 0 } app ? $"{app}_{version}.manifest" : null;

    // The loader build for an architecture (the definition's default when none was probed).
    public LoaderArtifact? LoaderFor(string? arch) => Loaders?.FirstOrDefault(l => l.Arch == (arch ?? DefaultArch));

    // Mods are supported for a game that declares a loader to install them with.
    public bool SupportsMods => Loaders is { Count: > 0 };

    // The binary to look for and start on this OS: the native one when declared, else the main one.
    public string? ExecutableFor(string os) => NativeExecutables?.GetValueOrDefault(os) ?? MainExecutable;

    // DepotDownloader writes files without the executable bit Steam gives them; the native binary
    // of a tree Phaket owns (cache staging, a package) gets u+x/g+x/o+x so it can be started.
    public void MarkNativeExecutable(string root, string os)
    {
        if (OperatingSystem.IsWindows() || NativeExecutables?.GetValueOrDefault(os) is not { } name) return;
        var path = Path.Combine(root, name);
        var info = new FileInfo(path);
        if (!info.Exists || info.LinkTarget is not null) return;
        File.SetUnixFileMode(path, File.GetUnixFileMode(path)
            | UnixFileMode.UserExecute | UnixFileMode.GroupExecute | UnixFileMode.OtherExecute);
    }

    // The game file a tree must hold on this OS: the native binary or the main one.
    public bool HasExecutable(string root, string os) =>
        new[] { NativeExecutables?.GetValueOrDefault(os), MainExecutable }
            .Any(name => !string.IsNullOrEmpty(name) && File.Exists(Path.Combine(root, name)));

    public bool AllowsWrite(string relativePath) =>
        WritableAreas.Any(pattern => Glob.IsMatch(pattern, relativePath));

    // The declared save paths when they hold saves on this OS, else the game's real folders;
    // both may be absent. Only these are ever read to seed a package.
    public IReadOnlyList<string>? SaveSourcesFor(string os) =>
        SaveLocations is null ? SavePaths : SaveLocations.For(os) ?? [];

    // A definition path: "~/..." in the user's home, otherwise absolute. Anything else (a
    // "profile://" copy, a relative path) is not where the game reads its saves: null.
    // A definition always writes "/" (one catalog for every OS), so the separator is rewritten to
    // the host's here: Path.Combine keeps "/" inside a segment, which no Windows path may hold.
    public static string? ResolveLocation(string path, string home)
    {
        if (path.Length > 1 && path[0] == '~' && (path[1] == '/' || path[1] == '\\'))
            return Path.Combine(home, path[2..].Replace('\\', Path.DirectorySeparatorChar).Replace('/', Path.DirectorySeparatorChar));
        return Path.IsPathRooted(path) ? path : null;
    }

    // OS to download/install the artifact for: the game's own platform, never the host's.
    public string ArtifactOs(string hostOs) =>
        Platforms is { Count: > 0 } systems && !systems.Contains(hostOs, StringComparer.Ordinal)
            ? systems[0] : hostOs;

    public LoaderLayout? Loader(string id, string? arch = null)
    {
        var layouts = LoaderLayouts?.Where(layout => layout.Id == id).ToArray() ?? [];
        if (arch is null) return layouts.FirstOrDefault();
        return layouts.FirstOrDefault(layout => layout.Variant == arch)
            ?? layouts.FirstOrDefault(layout => layout.Variant is not ("x86" or "x64"));
    }

    public IReadOnlyList<GameLaunchRequirement> LaunchRequirementsFor(string os) =>
        (LaunchRequirements ?? [])
            .Where(r => r.Os is not { Count: > 0 } systems || systems.Contains(os, StringComparer.Ordinal))
            .ToArray();

    public SavesIsolationMode SavesIsolationFor(string os) =>
        (SavesIsolation ?? new SavesIsolation()).For(os);

    public ParallelLaunchDeclaration? ParallelLaunchFor(string os) => ParallelLaunch?.For(os);
}

// Builds launcher-facing strings from declarative requirements. Values that could
// escape their quotes or inject shell code are rejected instead of sanitized away
// (same rule as Launch.LaunchTranslator): unsafe data needs manual review.
public static class GameLaunchOptions
{
    public static string? SteamLaunchOptions(GameDefinition definition, string os, bool includeOptional = false)
    {
        var parts = new List<string>();
        foreach (var requirement in definition.LaunchRequirementsFor(os))
        {
            if (requirement.Status == "optional" && !includeOptional) continue;
            if (requirement.Kind == "game-arg") { parts.Add(Validated(requirement).Value); continue; }
            var pair = requirement.Kind == "dll-override"
                ? $"{requirement.Name}={requirement.Value}"
                : requirement.Value;
            var name = requirement.Kind == "dll-override" ? "WINEDLLOVERRIDES" : Validated(requirement).Name;
            parts.Add($"{name}=\"{pair}\"");
        }
        if (parts.Count == 0) return null;
        return string.Join(" ", parts) + " %command%";
    }

    private static GameLaunchRequirement Validated(GameLaunchRequirement requirement)
    {
        var nameOk = System.Text.RegularExpressions.Regex.IsMatch(requirement.Name, @"^[A-Za-z_][A-Za-z0-9_.]*$");
        if (!nameOk)
            throw new PhaketException(ErrorCodes.ValidationFailed, ("detail", $"invalid launch requirement name: {requirement.Name}"));
        if (requirement.Value.Any(char.IsControl)
            || requirement.Value.Any(c => "\"$`\\;|&<>()".Contains(c)))
            throw new PhaketException(ErrorCodes.ValidationFailed,
                ("detail", $"launch requirement {requirement.Name} contains shell metacharacters and needs manual review"));
        return requirement;
    }
}

public static class GameDefinitionLoader
{
    private static readonly JsonSerializerOptions StrictOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
    };

    private sealed record DefinitionDto
    {
        public required string SchemaVersion { get; init; }
        public required string Slug { get; init; }
        public required IReadOnlyList<string> WritableAreas { get; init; }
        public IReadOnlyDictionary<string, string>? StoreIds { get; init; }
        public IReadOnlyList<LoaderLayout>? LoaderLayouts { get; init; }
        public DetectionDto? Detection { get; init; }
        public IReadOnlyDictionary<string, string>? Title { get; init; }
        public string? MainExecutable { get; init; }
        public IReadOnlyList<GameLaunchRequirement>? LaunchRequirements { get; init; }
        public IReadOnlyList<string>? Platforms { get; init; }
        public string? DefaultArch { get; init; }
        public GameSources? Sources { get; init; }
        public IReadOnlyList<string>? SavePaths { get; init; }
        public SavesIsolation? SavesIsolation { get; init; }
        public SaveLocationsByOs? SaveLocations { get; init; }
        public ParallelLaunch? ParallelLaunch { get; init; }
        public IReadOnlyDictionary<string, string>? NativeExecutables { get; init; }
        public IReadOnlyDictionary<string, string>? LoaderLaunchers { get; init; }
        public IReadOnlyDictionary<string, string>? StoreDepots { get; init; }
        public IReadOnlyList<LoaderArtifact>? Loaders { get; init; }
        public IReadOnlyDictionary<string, IReadOnlyList<LoaderLaunchRequirement>>? LoaderRequirements { get; init; }
        public bool FullGamePackages { get; init; }
        public IReadOnlyDictionary<string, IReadOnlyList<string>>? StoreAliases { get; init; }
        public VersionProbe? VersionProbe { get; init; }
        public string? EpicManifestMirror { get; init; }
    }

    private sealed record DetectionDto
    {
        public required string Strategy { get; init; }
    }

    // The definitions shipped next to the binaries: the one list of games Phaket supports (PAK-157).
    public static IReadOnlyList<GameDefinition> LoadShipped()
    {
        var dir = Path.Combine(AppContext.BaseDirectory, "definitions", "games");
        if (!Directory.Exists(dir)) return [];
        return Directory.GetFiles(dir, "*.yaml").Order(StringComparer.Ordinal)
            .Select(path => LoadYaml(File.ReadAllText(path))).ToArray();
    }

    public static GameDefinition LoadYaml(string yaml)
    {
        var element = RecipeParser.YamlToJsonElement(yaml);
        var schemaErrors = GameDefinitionSchema.Validate(element);
        if (schemaErrors.Count > 0)
            throw new PhaketException(schemaErrors[0].Code, schemaErrors[0].Parameters.Select(kv => (kv.Key, kv.Value)).ToArray());
        var dto = element.Deserialize<DefinitionDto>(StrictOptions)
            ?? throw new PhaketException(ErrorCodes.ValidationFailed, ("detail", "empty game definition"));
        if (dto.SchemaVersion != "game-definition/v0alpha1")
            throw new PhaketException(ErrorCodes.UnsupportedSchemaVersion, ("schemaVersion", dto.SchemaVersion));
        return new GameDefinition(dto.Slug, dto.WritableAreas, dto.StoreIds, dto.LoaderLayouts,
            dto.Detection?.Strategy, dto.Title, dto.MainExecutable, dto.LaunchRequirements,
            dto.Platforms, dto.DefaultArch, dto.Sources, dto.SavePaths, ValidatedIsolation(dto.SavesIsolation),
            ValidatedLocations(dto.SaveLocations), ValidatedParallelLaunch(dto.ParallelLaunch),
            PlainNames(dto.NativeExecutables), PlainNames(dto.LoaderLaunchers), dto.StoreDepots,
            dto.Loaders, dto.LoaderRequirements, dto.FullGamePackages, dto.StoreAliases, dto.VersionProbe, dto.EpicManifestMirror);
    }

    // A file name in the game's root, never a path that could leave it.
    private static IReadOnlyDictionary<string, string>? PlainNames(IReadOnlyDictionary<string, string>? names)
    {
        foreach (var (_, name) in names ?? new Dictionary<string, string>())
            if (name != Path.GetFileName(name) || name is "." or "..")
                throw new PhaketException(ErrorCodes.ValidationFailed, ("detail", $"not a plain file name: {name}"));
        return names;
    }

    // Only the two systems the rest of the definition names; anything else is a typo, not data.
    private static SaveLocationsByOs? ValidatedLocations(SaveLocationsByOs? locations)
    {
        if (locations is null) return null;
        foreach (var (os, _) in locations.Os ?? new Dictionary<string, IReadOnlyList<string>>())
            if (os is not ("windows" or "linux"))
                throw new PhaketException(ErrorCodes.ValidationFailed, ("detail", $"unknown save locations os: {os}"));
        return locations;
    }

    // An unsafe or unknown mode is refused here, not silently downgraded: a definition that
    // promises isolation must be correct, and the alternative (Shared) is a plain edit away.
    private static SavesIsolation? ValidatedIsolation(SavesIsolation? isolation)
    {
        if (isolation?.Os is null) return isolation;
        foreach (var (os, mode) in isolation.Os)
        {
            if (os is not ("windows" or "linux"))
                throw new PhaketException(ErrorCodes.ValidationFailed, ("detail", $"unknown saves isolation os: {os}"));
            if (mode.Mode is not (SavesIsolationMode.EnvRedirect or SavesIsolationMode.Shared))
                throw new PhaketException(ErrorCodes.ValidationFailed,
                    ("detail", $"unsupported saves isolation mode for {os}: {mode.Mode}"));
            if (mode.Mode != SavesIsolationMode.EnvRedirect) continue;
            if (mode.Env is not { Count: > 0 } keys || keys.Any(key => !SavesIsolationPlanner.IsSafeName(key)))
                throw new PhaketException(ErrorCodes.ValidationFailed,
                    ("detail", $"saves isolation env keys for {os} are missing or outside the allowed set"));
        }
        return isolation;
    }

    private static ParallelLaunch? ValidatedParallelLaunch(ParallelLaunch? parallel)
    {
        if (parallel?.Os is null) return parallel;
        foreach (var (os, declaration) in parallel.Os)
        {
            if (os is not ("windows" or "linux"))
                throw new PhaketException(ErrorCodes.ValidationFailed, ("detail", $"unknown parallel launch os: {os}"));
            if (declaration.Status is not ("supported" or "not-supported"))
                throw new PhaketException(ErrorCodes.ValidationFailed,
                    ("detail", $"unsupported parallel launch status for {os}: {declaration.Status}"));
            if (declaration.Status == "supported")
            {
                if (declaration.Reason is not null)
                    throw new PhaketException(ErrorCodes.ValidationFailed,
                        ("detail", $"supported parallel launch for {os} must not declare a reason"));
                continue;
            }
            if (!ParallelLaunchReason.IsNotSupportedCode(declaration.Reason ?? ""))
                throw new PhaketException(ErrorCodes.ValidationFailed,
                    ("detail", $"unsupported parallel launch reason for {os}: {declaration.Reason}"));
        }
        return parallel;
    }
}

public static class SourcePolicy
{
    private static readonly object GitHubGate = new();
    private static readonly HashSet<string> GitHubRepos = new(StringComparer.OrdinalIgnoreCase)
    {
        "AU-Avengers/TOU-Mira",
        "BepInEx/BepInEx",
    };

    // Test seam: in a test process a flow resolves GitHub URLs against the entries it registered
    // itself, so a probe repository added by one test is not handed to a test running beside it,
    // and the process-wide list stays untouched. `set` receives the flow's entries (null when it
    // registered none) and returns the new ones; production never installs the hook.
    private static Action<Func<ImmutableHashSet<string>?, ImmutableHashSet<string>?>>? githubReposHook;

    // Compiled in Release too: CI runs the suites with -c Release, where a DEBUG-only seam
    // would leave the process-wide allowlist unisolated.
    internal static void UseIsolatedGitHubRepos(Action<Func<ImmutableHashSet<string>?, ImmutableHashSet<string>?>> set)
    {
        githubReposHook = set;
        set(_ => []);
    }

    private static ImmutableHashSet<string>? CurrentGitHubRepos()
    {
        ImmutableHashSet<string>? isolated = null;
        if (githubReposHook is not null) githubReposHook(repos => { isolated = repos; return repos; });
        else lock (GitHubGate) isolated = [.. GitHubRepos];
        return isolated;
    }

    // allow: false lets a test drop its own probe entry instead of leaving it for other tests.
    public static void AllowGitHubRepository(string ownerAndRepo, bool allow = true)
    {
        if (!IsValidGitHubRepository(ownerAndRepo))
            throw new ArgumentException("Expected a GitHub owner/repository pair.", nameof(ownerAndRepo));
        if (githubReposHook is null)
        {
            lock (GitHubGate)
            {
                if (allow) GitHubRepos.Add(ownerAndRepo);
                else GitHubRepos.Remove(ownerAndRepo);
            }
            return;
        }
        githubReposHook(repos => allow ? (repos ?? []).Add(ownerAndRepo) : (repos ?? []).Remove(ownerAndRepo));
    }

    // Catalog artifacts come from the trusted server and are pinned by sha256.
    // Registering the GitHub release repository makes the URL pass the same
    // allowlist the Thunderstore/GitHub modpack paths use.
    public static void AllowModArtifact(string source, string? sha256)
    {
        if (sha256 is null || !Uri.TryCreate(source, UriKind.Absolute, out var uri)
            || uri.Scheme != Uri.UriSchemeHttps) return;
        if (!uri.Host.Equals("github.com", StringComparison.OrdinalIgnoreCase)) return;
        var match = System.Text.RegularExpressions.Regex.Match(uri.AbsolutePath, "^/([^/]+/[^/]+)/releases/download/");
        if (match.Success && IsValidGitHubRepository(match.Groups[1].Value))
            AllowGitHubRepository(match.Groups[1].Value);
    }

    public static bool IsValidGitHubRepository(string? ownerAndRepo) => ownerAndRepo is not null
        && System.Text.RegularExpressions.Regex.IsMatch(ownerAndRepo,
            @"^[A-Za-z0-9][A-Za-z0-9_-]{0,99}/[A-Za-z0-9][A-Za-z0-9_.-]{0,99}$",
            System.Text.RegularExpressions.RegexOptions.CultureInvariant);

    public static bool IsGitHubAssetUrl(string source) => Uri.TryCreate(source, UriKind.Absolute, out var uri)
        && uri.Scheme == Uri.UriSchemeHttps && uri.IsDefaultPort && uri.UserInfo.Length == 0
        && uri.Fragment.Length == 0 && uri.Host.Equals("github.com", StringComparison.OrdinalIgnoreCase);

    public static bool IsAllowedGitHubReleaseAsset(string source, string ownerAndRepo, string tag, string assetName)
    {
        if (!IsValidGitHubRepository(ownerAndRepo) || string.IsNullOrWhiteSpace(tag) || string.IsNullOrWhiteSpace(assetName)
            || !Uri.TryCreate(source, UriKind.Absolute, out var uri) || !IsGitHubAssetUrl(source)) return false;
        if (CurrentGitHubRepos() is not { } allowed || !allowed.Contains(ownerAndRepo)) return false;
        var parts = uri.AbsolutePath.Split('/', StringSplitOptions.RemoveEmptyEntries);
        return parts.Length == 6
            && string.Equals(parts[0] + "/" + parts[1], ownerAndRepo, StringComparison.OrdinalIgnoreCase)
            && parts[2] == "releases" && parts[3] == "download"
            && Uri.UnescapeDataString(parts[4]) == tag
            && string.Equals(Uri.UnescapeDataString(parts[5]), assetName, StringComparison.Ordinal);
    }

    // Thunderstore's download URL redirects to ccdn.thunderstore.io. GitHub release
    // links may redirect to their asset CDN; every hop is checked by HttpPackageTransport.
    public static bool IsAllowedHttpsSource(string source, string? sha256 = null)
    {
        if (!Uri.TryCreate(source, UriKind.Absolute, out var uri) || uri.Scheme != Uri.UriSchemeHttps
            || !uri.IsDefaultPort || uri.UserInfo.Length > 0 || uri.Fragment.Length > 0) return false;
        if (uri.Host.Equals("builds.bepinex.dev", StringComparison.OrdinalIgnoreCase)) return sha256 is not null;
        if (uri.Host.Equals("github.com", StringComparison.OrdinalIgnoreCase))
        {
            var match = System.Text.RegularExpressions.Regex.Match(uri.AbsolutePath, "^/([^/]+/[^/]+)/releases/download/");
            if (!match.Success) return false;
            return CurrentGitHubRepos()?.Contains(match.Groups[1].Value) is true;
        }
        if (uri.Host.Equals("objects.githubusercontent.com", StringComparison.OrdinalIgnoreCase)
            || uri.Host.Equals("release-assets.githubusercontent.com", StringComparison.OrdinalIgnoreCase)) return true;
        // SusModder CDN hosts (SUSModder 3.x API/CDN). Accepted only with a declared
        // sha256: the checksum, not the host, is the integrity anchor.
        if (uri.Host.Equals("susmodder-cdn.ovh", StringComparison.OrdinalIgnoreCase)
            || uri.Host.Equals("api.susmodder-cdn.ovh", StringComparison.OrdinalIgnoreCase)
            || uri.Host.Equals("susmodder.app", StringComparison.OrdinalIgnoreCase)
            // susmodder-cdn.ovh redirects large artifacts to this CDN host.
            || uri.Host.Equals("cdn.susmodder.app", StringComparison.OrdinalIgnoreCase))
            return sha256 is not null;
        if (uri.Host.Equals("thunderstore.io", StringComparison.OrdinalIgnoreCase))
            return System.Text.RegularExpressions.Regex.IsMatch(uri.AbsolutePath, "^/package/download/[^/]+/[^/]+/[^/]+/$");
        if (uri.Host.Equals("ccdn.thunderstore.io", StringComparison.OrdinalIgnoreCase))
            return uri.AbsolutePath.StartsWith("/live/repository/packages/", StringComparison.Ordinal);
        return uri.Host.Equals("api.thunderstore.io", StringComparison.OrdinalIgnoreCase);
    }

    public static bool IsAllowedTransportSource(string source) => IsAllowedHttpsSource(source)
        || Uri.TryCreate(source, UriKind.Absolute, out var uri) && uri.Scheme == Uri.UriSchemeHttps
            && uri.IsDefaultPort && uri.UserInfo.Length == 0 && uri.Fragment.Length == 0
            && (uri.Host.Equals("builds.bepinex.dev", StringComparison.OrdinalIgnoreCase)
                // Integrity is enforced by the declared sha256 in PackageDownloader.
                || uri.Host.Equals("susmodder-cdn.ovh", StringComparison.OrdinalIgnoreCase)
                || uri.Host.Equals("api.susmodder-cdn.ovh", StringComparison.OrdinalIgnoreCase)
                || uri.Host.Equals("susmodder.app", StringComparison.OrdinalIgnoreCase)
                || uri.Host.Equals("cdn.susmodder.app", StringComparison.OrdinalIgnoreCase));
}
