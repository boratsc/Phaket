using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using Phaket.Core.Omrl;

namespace Phaket.Core.Platforms;

public sealed record OwnedEpicGame(string AppName, string Namespace, string CatalogItemId, string Title, bool Installable, string Source,
    string CoverUrl = "", string HeroUrl = "");

public sealed class EpicLibraryService
{
    private const string Library = "https://library-service.live.use1a.on.epicgames.com/library/api/public/items?includeMetadata=true";
    private const string Assets = "https://launcher-public-service-prod06.ol.epicgames.com/launcher/api/public/assets/Windows?label=Live";
    private const string CatalogItems = "https://catalog-public-service-prod06.ol.epicgames.com/catalog/api/shared/namespace/{0}/bulk/items?{1}&includeDLCDetails=true&includeMainGameDetails=true&country=US&locale=en-US";
    private const string Entitlements = "https://entitlement-public-service-prod08.ol.epicgames.com/entitlement/api/account/{0}/entitlements?start=0&count=1000";
    private readonly Func<Task<string>> tokenProvider;
    private readonly HttpClient http;
    private readonly string accountId;
    private readonly IReadOnlyList<GameDefinition> definitions;

    public EpicLibraryService(Func<Task<string>> tokenProvider, HttpClient http, string accountId, IReadOnlyList<GameDefinition> definitions)
    { this.tokenProvider = tokenProvider; this.http = http; this.accountId = accountId; this.definitions = definitions; }

    public async Task<IReadOnlyList<OwnedEpicGame>> GetOwnedGamesAsync(CancellationToken ct = default)
    {
        string token = await tokenProvider();
        var byId = new Dictionary<string, OwnedEpicGame>(StringComparer.OrdinalIgnoreCase);
        try
        {
            string? cursor = null;
            var seenCursors = new HashSet<string>(StringComparer.Ordinal);
            for (int page = 0; page < 20; page++)
            {
                var url = Library + (cursor is null ? "" : "&cursor=" + Uri.EscapeDataString(cursor));
                using var pageRequest = new HttpRequestMessage(HttpMethod.Get, url);
                pageRequest.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
                using var response = await http.SendAsync(pageRequest, ct);
                Ensure(response);
                using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync(ct));
                foreach (var item in doc.RootElement.GetProperty("records").EnumerateArray())
                {
                    var game = Parse(item, false, "library");
                if (game is not null) byId[Key(game)] = game;
                }
                cursor = doc.RootElement.TryGetProperty("responseMetadata", out var meta) && meta.TryGetProperty("nextCursor", out var next) ? next.GetString() : null;
                if (string.IsNullOrEmpty(cursor) || !seenCursors.Add(cursor)) break;
            }
        }
        catch (PhaketException) { throw; }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch { throw new PhaketException("EPIC_LIBRARY_UNAVAILABLE", ("source", "library")); }

        await MergeAsync(Assets, "assets", byId, true, token, ct);
        await MergeAsync(string.Format(Entitlements, Uri.EscapeDataString(accountId)), "entitlements", byId, false, token, ct);
        await DescribeAsync(byId, token, ct);
        return byId.Values.ToArray();
    }

    private async Task MergeAsync(string url, string source, Dictionary<string, OwnedEpicGame> games, bool installable, string token, CancellationToken ct)
    {
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, url);
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
            using var response = await http.SendAsync(request, ct);
            Ensure(response);
            using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync(ct));
            var records = doc.RootElement.ValueKind == JsonValueKind.Array ? doc.RootElement : doc.RootElement.GetProperty("records");
            foreach (var item in records.EnumerateArray())
            {
                var game = Parse(item, installable, source);
                if (game is null) continue;
                string key = Key(game);
                if (games.TryGetValue(key, out var old)) games[key] = old with { Installable = old.Installable || installable, Source = old.Source + "+" + source, Title = old.Title.Length > 0 ? old.Title : game.Title };
                else games[key] = game;
            }
        }
        catch (PhaketException ex) when (ex.Error.Code == "EPIC_TOKEN_INVALID") { throw; }
        catch (PhaketException) { /* optional source unavailable; retain other sources */ }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch { /* optional source unavailable; retain other sources */ }
    }

    // The library and assets lists carry no title: without the catalog the launcher's
    // code name (Stellula, Thrush) or a hex id was shown. The catalog also says what is
    // not a game (hidden add-ons, engines) and has the box art, as legendary/Heroic use it.
    // shortcut: one catalog call per namespace on every refresh, no disk cache; cache it if refreshes get slow.
    // One id= per item: a comma list makes the catalog answer {} for the whole namespace.
    private async Task DescribeAsync(Dictionary<string, OwnedEpicGame> games, string token, CancellationToken ct)
    {
        var groups = games.Values.Where(g => g.Namespace.Length > 0 && g.CatalogItemId.Length > 0).GroupBy(g => g.Namespace).ToArray();
        var found = new System.Collections.Concurrent.ConcurrentDictionary<string, JsonElement>(StringComparer.OrdinalIgnoreCase);
        await Parallel.ForEachAsync(groups, new ParallelOptions { MaxDegreeOfParallelism = 6, CancellationToken = ct }, async (group, token2) =>
        {
            try
            {
                var url = string.Format(CatalogItems, Uri.EscapeDataString(group.Key), string.Join("&", group.Select(g => "id=" + Uri.EscapeDataString(g.CatalogItemId))));
                using var request = new HttpRequestMessage(HttpMethod.Get, url);
                request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
                using var response = await http.SendAsync(request, token2);
                if (!response.IsSuccessStatusCode) return;
                using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync(token2));
                if (doc.RootElement.ValueKind != JsonValueKind.Object) return;
                foreach (var item in doc.RootElement.EnumerateObject()) found[item.Name] = item.Value.Clone();
            }
            catch (OperationCanceledException) when (token2.IsCancellationRequested) { throw; }
            catch { /* the catalog is optional: the game keeps its library name */ }
        });
        foreach (var (key, game) in games.ToArray())
        {
            if (!found.TryGetValue(game.CatalogItemId, out var item)) continue;
            bool Is(string id) => id == game.AppName || id == game.CatalogItemId || id == game.Namespace;
            bool known = definitions.Any(d => d.StoreIds?.TryGetValue("epic", out var id) == true && Is(id)
                || d.StoreAliases?.GetValueOrDefault("epic")?.Any(alias => alias.Equals(game.CatalogItemId, StringComparison.OrdinalIgnoreCase) || Is(alias)) == true);
            var categories = item.TryGetProperty("categories", out var c) && c.ValueKind == JsonValueKind.Array
                ? c.EnumerateArray().Select(x => x.TryGetProperty("path", out var p) ? p.GetString() : null).ToArray() : [];
            // Add-ons (LEGO Fortnite / Save the World content) are "hidden" and point at a main game.
            if (!known && ((categories.Length > 0 && !categories.Contains("games")) || item.TryGetProperty("mainGameItem", out _))) { games.Remove(key); continue; }
            string title = item.TryGetProperty("title", out var t) ? t.GetString() ?? "" : "";
            games[key] = game with
            {
                Title = title.Length > 0 && !known ? title : game.Title,
                CoverUrl = Image(item, "DieselGameBoxTall", "OfferImageTall"),
                HeroUrl = Image(item, "DieselGameBox", "OfferImageWide"),
            };
        }
    }

    private static string Image(JsonElement item, params string[] types)
    {
        if (!item.TryGetProperty("keyImages", out var images) || images.ValueKind != JsonValueKind.Array) return "";
        foreach (var type in types)
            foreach (var image in images.EnumerateArray())
                if (image.TryGetProperty("type", out var t) && t.GetString() == type && image.TryGetProperty("url", out var u) &&
                    Uri.TryCreate(u.GetString(), UriKind.Absolute, out var uri) && uri.Scheme == Uri.UriSchemeHttps)
                    return uri.AbsoluteUri;
        return "";
    }

    private static void Ensure(HttpResponseMessage response)
    {
        if (response.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
            throw new PhaketException("EPIC_TOKEN_INVALID", ("loc", "relogin"));
        if (!response.IsSuccessStatusCode) throw new HttpRequestException("Epic API unavailable");
    }

    private static string Key(OwnedEpicGame game) => game.CatalogItemId.Length > 0 ? game.CatalogItemId : game.AppName;

    private OwnedEpicGame? Parse(JsonElement item, bool installable, string source)
    {
        string Read(string key) => item.TryGetProperty(key, out var value) ? value.GetString() ?? "" : "";
        string app = Read("appName"), ns = Read("namespace"), catalog = Read("catalogItemId");
        // DLC, editions and unpacked entitlements carry no appName: they are filtered
        // silently, one warning per item was spam on every library refresh.
        if (string.IsNullOrWhiteSpace(app)) return null;
        if (catalog.Length == 0 && item.TryGetProperty("entitlementName", out var entitlement)) catalog = entitlement.GetString() ?? "";
        if (app.Length == 0 && catalog.Length == 0) return null;
        string title = Read("title");
        if (title.Length == 0 && item.TryGetProperty("metadata", out var metadata) && metadata.TryGetProperty("title", out var metaTitle)) title = metaTitle.GetString() ?? "";
        // PAK-157: the game's Epic ids (app name and any alias such as the catalog item) live in its definition.
        bool Matches(string id) => id.Length > 0 && (id.Equals(app, StringComparison.OrdinalIgnoreCase)
            || id.Equals(catalog, StringComparison.OrdinalIgnoreCase) || id.Equals(ns, StringComparison.OrdinalIgnoreCase));
        var definition = definitions.FirstOrDefault(d => d.StoreIds?.TryGetValue("epic", out var id) == true && Matches(id)
            || d.StoreAliases?.GetValueOrDefault("epic")?.Any(Matches) == true);
        title = title.Length > 0 ? title : definition?.Title?.GetValueOrDefault("en") ?? app;
        return new OwnedEpicGame(app, ns, catalog, title, installable, source);
    }
}
