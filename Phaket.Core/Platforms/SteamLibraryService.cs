using Phaket.Core.Omrl;
using System.Text.Json;

namespace Phaket.Core.Platforms;

public sealed record OwnedSteamGame(string AppId, string Name, int? PlaytimeMinutes, GameDefinition? Definition, string Source, bool LowerConfidence,
    string CoverPath = "");

public sealed class SteamLibraryService(string steamId, IReadOnlyList<GameDefinition> definitions, string? dataRoot = null, string? userProfile = null)
{
    public async Task<IReadOnlyList<OwnedSteamGame>> GetOwnedGamesAsync(CancellationToken ct = default)
    {
        if (steamId.Length != 17 || steamId.Any(c => c is < '0' or > '9')) throw new ArgumentException("Invalid Steam ID", nameof(steamId));
        ct.ThrowIfCancellationRequested();
        var adapter = new SteamAdapter(definitions);
        var os = OperatingSystem.IsWindows() ? "windows" : "linux";
        var home = userProfile ?? Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        var local = adapter.DetectInstallations(os, home);
        // The client's cache lists the whole library (not only installed games) with types and box art.
        var client = new Dictionary<string, (SteamAppInfo.App App, string? Cover)>(StringComparer.Ordinal);
        foreach (var root in SteamAdapter.DefaultSteamRoots(os, home).Where(Directory.Exists).DistinctBy(r => SteamAdapter.RealPath(r)))
        {
            try { foreach (var owned in SteamAppInfo.OwnedGames(root)) client.TryAdd(owned.App.AppId, owned); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { /* no cache: installed games only */ }
        }
        GameDefinition? Definition(string appId) => definitions.FirstOrDefault(d => d.StoreIds?.GetValueOrDefault("steam") == appId);
        var games = local.Where(i => !SteamAdapter.IsSteamTool(i)).Select(i => new OwnedSteamGame(i.Manifest.AppId, i.Manifest.Name, null,
                Definition(i.Manifest.AppId), "local", false, client.GetValueOrDefault(i.Manifest.AppId).Cover ?? ""))
            .Concat(client.Values.OrderBy(c => c.App.Name, StringComparer.CurrentCultureIgnoreCase)
                .Select(c => new OwnedSteamGame(c.App.AppId, c.App.Name, null, Definition(c.App.AppId), "steam-client", false, c.Cover ?? "")))
            .DistinctBy(g => g.AppId).ToArray();
        var registered = Path.Combine(dataRoot ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "phaket"), "steam-installs.json");
        if (!File.Exists(registered)) return games;
        try
        {
            var records = JsonSerializer.Deserialize<List<DepotRecordedInstallation>>(await File.ReadAllTextAsync(registered, ct)) ?? [];
            return games.Concat(records.Where(r => !games.Any(g => g.AppId == r.AppId)).Select(r => new OwnedSteamGame(r.AppId, Path.GetFileName(r.TargetPath), null,
                definitions.FirstOrDefault(d => d.StoreIds?.GetValueOrDefault("steam") == r.AppId), "local", false)))
                .DistinctBy(g => g.AppId).ToArray();
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException) { return games; }
    }
}
