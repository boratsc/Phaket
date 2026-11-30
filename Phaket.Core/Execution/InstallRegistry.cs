using Phaket.Core.Omrl;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Phaket.Core.Execution;

// A completed recipe installation, remembered so the host can launch or
// uninstall it later. The ownership ledger (StateRoot) holds the file-level
// truth; this record only locates the installation.
public sealed record InstalledRecipe(
    string RecipeId, string RecipeVersion, string GameSlug, string Store,
    string GameRoot, string ProfileRoot, string StagingRoot, string StateRoot,
    string? SandboxRoot, DateTimeOffset InstalledAt, string ModFullName = "", string ModVersion = "",
    // "unverified" when the catalog declared no sha256 for the package (Thunderstore v1 API
    // does not publish them); null means the declared hash was verified.
    string? ArtifactIntegrity = null,
    // PAK-144 version pin: while pinned, the game build the mods were installed
    // against is compared with what Steam has now, and a mismatch is reported
    // instead of being silently updated over. Null = not pinned.
    DateTimeOffset? PinnedAt = null, string? PinnedBuildId = null, string? PinnedManifestId = null,
    // PAK-146 D: optional package identity. Older in-place installs leave these null;
    // a package can then be materialized on first launch from its immutable cache.
    string? PackageId = null, string? PackageName = null, string? VanillaCacheDirectory = null)
{
    [JsonIgnore] public bool IsPinned => PinnedAt is not null;
}

public sealed class InstallRegistry
{
    private static readonly JsonSerializerOptions Options = new()
    {
        WriteIndented = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    private readonly string path;
    public InstallRegistry(string filePath) => path = filePath;

    public IReadOnlyList<InstalledRecipe> All()
    {
        if (!File.Exists(path)) return [];
        try { return JsonSerializer.Deserialize<List<InstalledRecipe>>(File.ReadAllText(path), Options) ?? []; }
        catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException or NotSupportedException)
        {
            // PAK-161: an unreadable registry reads as empty for display, says why in the log, and
            // is never overwritten (Save refuses) — the user's install records stay on disk.
            System.Diagnostics.Trace.TraceError("phaket: install registry {0} is unreadable: {1}", path, ex.Message);
            return [];
        }
    }

    private bool Unreadable()
    {
        if (!File.Exists(path)) return false;
        try { JsonSerializer.Deserialize<List<InstalledRecipe>>(File.ReadAllText(path), Options); return false; }
        catch (Exception ex) when (ex is JsonException or NotSupportedException) { return true; }
    }

    public IReadOnlyList<InstalledRecipe> ForGame(string gameSlug) =>
        All().Where(e => e.GameSlug == gameSlug).ToArray();

    public void Add(InstalledRecipe entry)
    {
        var entries = All().Where(e => !(e.RecipeId == entry.RecipeId && e.GameRoot == entry.GameRoot)).ToList();
        entries.Add(entry);
        Save(entries);
    }

    // Pins the current build (the caller may pass nulls for "unknown").
    public void Pin(InstalledRecipe entry) =>
        Add(entry with { PinnedAt = DateTimeOffset.UtcNow, PinnedBuildId = null, PinnedManifestId = null });

    public void Pin(InstalledRecipe entry, string? buildId, string? manifestId) =>
        Add(entry with { PinnedAt = DateTimeOffset.UtcNow, PinnedBuildId = buildId, PinnedManifestId = manifestId });

    // Explicit unpin: drops the pin fields and keeps everything else as it was.
    public void Unpin(string recipeId, string gameRoot) => UpdatePin(recipeId, gameRoot, null, null, null);

    private void UpdatePin(string recipeId, string gameRoot, DateTimeOffset? pinnedAt, string? buildId, string? manifestId)
    {
        bool found = false;
        var entries = All().Select(e =>
        {
            if (e.RecipeId != recipeId || e.GameRoot != gameRoot) return e;
            found = true;
            return e with { PinnedAt = pinnedAt, PinnedBuildId = buildId, PinnedManifestId = manifestId };
        }).ToList();
        if (found) Save(entries);
    }

    public void Remove(string recipeId, string gameRoot)
    {
        var entries = All().Where(e => !(e.RecipeId == recipeId && e.GameRoot == gameRoot)).ToList();
        Save(entries);
    }

    private void Save(List<InstalledRecipe> entries)
    {
        // A registry that could not be read was shown as empty; writing now would replace every
        // record in it with this one change.
        if (Unreadable())
            throw new PhaketException(ErrorCodes.ValidationFailed, ("detail", $"install registry {path} is unreadable; it was not overwritten"));
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var temp = path + ".tmp";
        File.WriteAllText(temp, JsonSerializer.Serialize(entries, Options));
        File.Move(temp, path, overwrite: true);
    }
}