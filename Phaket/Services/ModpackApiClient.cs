using System.Net.Http;
using System.Net.Http.Headers;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Phaket.Services;

public sealed record ModpackSearchPage(IReadOnlyList<ModpackDefinition> Packages, string? NextCursor, bool IsOffline = false);
public sealed record ModpackDetail(ModpackDefinition Package, bool IsOffline = false);
public sealed record ModpackPublishResult(string Slug, int Version);

// A publication the server refused: its stable error code (null when the body named none).
public sealed class ModpackPublishException(int status, string? code)
    : HttpRequestException($"package publication refused: {status} {code}")
{
    public int Status { get; } = status;
    public string? Code { get; } = code;

    // The message key for the user, pl/en (Catalog.PublishError.<CODE>), else the generic failure.
    public static string MessageKey(Exception ex) => ex switch
    {
        ModpackPublishException { Code: { } code } when Known.Contains(code) => "Catalog.PublishError." + code,
        ModpackPublishException { Code: { } code } when code.StartsWith("DEVICE_", StringComparison.Ordinal) => "Catalog.PublishError.DEVICE",
        ArgumentException or InvalidOperationException => "Catalog.PublishInvalid",
        _ => "Catalog.PublishFailed",
    };

    private static readonly HashSet<string> Known = new(StringComparer.Ordinal)
    {
        "PACKAGE_SLUG_TAKEN", "COMPATIBILITY_BLOCKED", "PACKAGE_MOD_NOT_FOUND", "PACKAGE_DEPENDENCY_INVALID",
        "PACKAGE_INVALID_RULE", "PACKAGE_SCHEMA_UNSUPPORTED", "INVALID_PACKAGE", "RATE_LIMITED",
    };
}

public interface IModpackApiClient
{
    Task<ModpackSearchPage> SearchAsync(string gameId, string? query, string? cursor = null, CancellationToken cancellationToken = default);
    Task<ModpackDefinition?> GetAsync(string slug, CancellationToken cancellationToken = default);
}

public sealed class ModpackApiClient : IModpackApiClient, IDisposable
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);
    private readonly HttpClient http;
    private readonly bool ownsHttp;
    private readonly string cacheDirectory;
    private readonly ISignedRequestSigner? signer;

    public ModpackApiClient(string endpoint) : this(CreateHttpClient(endpoint),
        Path.Combine(Phaket.Core.AppPaths.Config, "modpack-cache"), true,
        DeviceIdentityServices.Current?.Signer) { }

    public ModpackApiClient(string endpoint, string appDataRoot) : this(CreateHttpClient(endpoint),
        Path.Combine(appDataRoot, "modpack-cache"), true, DeviceIdentityServices.Current?.Signer) { }

    public ModpackApiClient(HttpClient http) : this(http,
        Path.Combine(Phaket.Core.AppPaths.Config, "modpack-cache"), false,
        DeviceIdentityServices.Current?.Signer) { }

    internal ModpackApiClient(HttpClient http, string appDataRoot) : this(http, Path.Combine(appDataRoot, "modpack-cache"), false,
        DeviceIdentityServices.Current?.Signer) { }

    internal ModpackApiClient(HttpClient http, string appDataRoot, ISignedRequestSigner signer) : this(http,
        Path.Combine(appDataRoot, "modpack-cache"), false, signer) { }

    private ModpackApiClient(HttpClient http, string cacheDirectory, bool ownsHttp, ISignedRequestSigner? signer)
    { this.http = http ?? throw new ArgumentNullException(nameof(http)); this.cacheDirectory = cacheDirectory; this.ownsHttp = ownsHttp; this.signer = signer; }

    private static HttpClient CreateHttpClient(string endpoint) => DeviceIdentityServices.Current?.CreateHttpClient(endpoint) ?? new HttpClient
    {
        BaseAddress = EnsureEndpoint(endpoint),
        Timeout = TimeSpan.FromSeconds(15)
    };

    public async Task<ModpackSearchPage> SearchAsync(string gameId, string? query, string? cursor = null,
        CancellationToken cancellationToken = default)
    {
        var path = $"/packages?game={Uri.EscapeDataString(gameId)}&q={Uri.EscapeDataString(query?.Trim() ?? "")}&limit=50";
        if (!string.IsNullOrEmpty(cursor)) path += "&cursor=" + Uri.EscapeDataString(cursor);
        try
        {
            using var response = await http.GetAsync(path, cancellationToken);
            response.EnsureSuccessStatusCode();
            var text = await response.Content.ReadAsStringAsync(cancellationToken);
            Phaket.Core.Catalog.ModCatalogSigning.Verify(response, text, RequestUri(path)); // PAK-153
            using var json = JsonDocument.Parse(text);
            var root = json.RootElement;
            var packages = root.GetProperty("packages").EnumerateArray().Select(ParseSearch).ToArray();
            var next = root.TryGetProperty("nextCursor", out var nextCursor) && nextCursor.ValueKind == JsonValueKind.String
                ? nextCursor.GetString() : null;
            try { SaveCache(gameId, query, cursor, new(packages, next)); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
            return new(packages, next);
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or IOException or JsonException or Phaket.Core.Omrl.PhaketException)
        {
            var cached = LoadCache(gameId, query, cursor);
            return new(cached?.Packages ?? [], cached?.NextCursor, true);
        }
    }

    public async Task<ModpackDefinition?> GetAsync(string slug, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(slug) || slug.Length > 80 || slug.Any(c => !char.IsAsciiLetterOrDigit(c) && c != '-'))
            throw new ArgumentException("Invalid package slug.", nameof(slug));
        try
        {
            using var response = await http.GetAsync("/packages/" + Uri.EscapeDataString(slug), cancellationToken);
            if (response.StatusCode == System.Net.HttpStatusCode.NotFound) return null;
            response.EnsureSuccessStatusCode();
            var text = await response.Content.ReadAsStringAsync(cancellationToken);
            Phaket.Core.Catalog.ModCatalogSigning.Verify(response, text, RequestUri("/packages/" + Uri.EscapeDataString(slug))); // PAK-153: the pack's contents decide the install
            using var json = JsonDocument.Parse(text);
            var detail = ParseDetail(json.RootElement);
            try { SaveDetailCache(slug, detail); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
            return detail;
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or IOException or JsonException or Phaket.Core.Omrl.PhaketException)
        {
            return LoadDetailCache(slug);
        }
    }

    public async Task<ModpackPublishResult> PublishAsync(ModpackDefinition package, string slug, bool createNew = true,
        CancellationToken cancellationToken = default)
    {
        // PAK-154: a pinned pack goes out as schema 2 with its game build. A server from before the
        // pin refuses the unknown field; the pack is then published as schema 1, as it was before.
        // Most precise first: the pin with its manifest hashes (Epic), the pin alone, then schema 1.
        var levels = package.Game is null ? [PinLevel.None]
            : package.Game.ManifestSha256 is { Count: > 0 } ? new[] { PinLevel.WithHashes, PinLevel.Pin, PinLevel.None }
            : [PinLevel.Pin, PinLevel.None];
        for (int i = 0; ; i++)
        {
            try { return await PublishSnapshotAsync(package, slug, createNew, levels[i], cancellationToken); }
            catch (ModpackPublishException ex) when (i + 1 < levels.Length && ex.Status == 400 && ex.Code is "PACKAGE_SCHEMA_UNSUPPORTED" or "INVALID_PACKAGE") { }
        }
    }

    private enum PinLevel { None, Pin, WithHashes }

    // Steam: build id + depot manifests. Epic: the manifest file(s), with their SHA-256 when asked.
    private static object GameNode(ModpackGamePin game, bool withHashes) => game.Store == "epic"
        ? withHashes && game.ManifestSha256 is { Count: > 0 } hashes
            ? new { store = game.Store, manifests = game.Manifests ?? [], manifestSha256 = hashes }
            : new { store = game.Store, manifests = game.Manifests ?? [] }
        : new { store = game.Store, buildId = game.BuildId, depots = game.Depots.Select(d => new { id = d.Id, manifestId = d.ManifestId }).ToArray() };

    // PAK-160: the owner withdraws a package it published (signed by the same device key, empty body).
    public async Task WithdrawAsync(string slug, CancellationToken cancellationToken = default)
    {
        if (signer is null) throw new InvalidOperationException("A registered-device signer is required to withdraw packages.");
        if (!ValidSlug(slug)) throw new ArgumentException("Invalid package slug.", nameof(slug));
        if (http.BaseAddress is null) throw new InvalidOperationException("The package API requires a base address.");
        using var request = new HttpRequestMessage(HttpMethod.Post, new Uri(http.BaseAddress, $"/packages/{Uri.EscapeDataString(slug)}/withdraw"))
        {
            Content = new ByteArrayContent([])
        };
        IReadOnlyDictionary<string, string> headers = await signer.SignAsync(request, cancellationToken);
        foreach (var (name, value) in headers)
            if (!request.Headers.Contains(name)) request.Headers.TryAddWithoutValidation(name, value);
        using var response = await http.SendAsync(request, cancellationToken);
        if (!response.IsSuccessStatusCode)
            throw new ModpackPublishException((int)response.StatusCode, await ErrorCodeAsync(response, cancellationToken));
    }

    private async Task<ModpackPublishResult> PublishSnapshotAsync(ModpackDefinition package, string slug, bool createNew, PinLevel level,
        CancellationToken cancellationToken)
    {
        bool pin = level != PinLevel.None;
        ArgumentNullException.ThrowIfNull(package);
        if (signer is null) throw new InvalidOperationException("A registered-device signer is required to publish packages.");
        if (!ValidSlug(slug) || !ValidPackage(package)) throw new ArgumentException("Invalid package publication request.", nameof(package));

        // The server's dependency graph only links items of this pack (by modName); a store's own
        // dependency strings (Thunderstore "owner-name-version") are resolved at install time instead.
        var names = package.Items.Select(item => item.Name).ToHashSet(StringComparer.Ordinal);
        var snapshot = new
        {
            schemaVersion = pin ? 2 : 1,
            game = pin && package.Game is { } game ? GameNode(game, level == PinLevel.WithHashes) : null,
            items = package.Items.Select(item => new
            {
                modName = item.Name,
                modVersion = item.Version,
                source = item.Source,
                // SusModder items identify the mod by the server's external id; it is optional
                // because the server also matches the full name ("SusModder-<name>").
                modId = item.Source is "thunderstore" or "susmodder" ? item.ModId : null,
                repo = item.Source == "github" ? item.Repository : null,
                tag = item.Source == "github" ? item.Tag : null,
                assetId = item.Source == "github" ? item.AssetId : null,
                // A GitHub asset's hash travels when the pack knows it (PAK-155); the local archive
                // path of a Nexus item never leaves the device.
                sha256 = item.Source == "github" ? item.Sha256 : null,
                link = item.Source == "nexus" ? item.Link : null,
                dependencies = item.Dependencies.Where(names.Contains).Distinct(StringComparer.Ordinal).ToArray(),
                rules = Array.Empty<object>()
            }).ToArray()
        };
        // A schema 1 snapshot carries no "game" key at all: a server from before the pin rejects unknown fields.
        var snapshotNode = JsonSerializer.SerializeToNode(snapshot, JsonOptions)!.AsObject();
        if (!pin) snapshotNode.Remove("game");
        object payload = createNew
            ? new { slug, gameId = package.GameId, name = package.Name, description = package.Description, snapshot = snapshotNode }
            : new { snapshot = snapshotNode };
        byte[] body = JsonSerializer.SerializeToUtf8Bytes(payload, JsonOptions);
        string path = createNew ? "/packages" : $"/packages/{Uri.EscapeDataString(slug)}/versions";
        if (http.BaseAddress is null) throw new InvalidOperationException("The package API requires a base address.");
        using var request = new HttpRequestMessage(HttpMethod.Post, new Uri(http.BaseAddress, path))
        {
            Content = new ByteArrayContent(body)
        };
        request.Content.Headers.ContentType = new MediaTypeHeaderValue("application/json");
        IReadOnlyDictionary<string, string> headers = await signer.SignAsync(request, cancellationToken);
        foreach (var (name, value) in headers)
            if (!request.Headers.Contains(name)) request.Headers.TryAddWithoutValidation(name, value);
        using var response = await http.SendAsync(request, cancellationToken);
        if (!response.IsSuccessStatusCode)
            throw new ModpackPublishException((int)response.StatusCode, await ErrorCodeAsync(response, cancellationToken));
        await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken);
        using var json = await JsonDocument.ParseAsync(stream, cancellationToken: cancellationToken);
        JsonElement root = json.RootElement;
        if (!root.TryGetProperty("slug", out var resultSlug) || resultSlug.GetString() != slug ||
            !root.TryGetProperty("version", out var version) || !version.TryGetInt32(out int number) || number < 1)
            throw new InvalidDataException("The package service returned an invalid publication result.");
        return new ModpackPublishResult(slug, number);
    }

    // The server answers a refusal as {"error":{"code":"PACKAGE_SLUG_TAKEN",...}}; anything else is no code.
    private static async Task<string?> ErrorCodeAsync(HttpResponseMessage response, CancellationToken cancellationToken)
    {
        try
        {
            await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken);
            using var json = await JsonDocument.ParseAsync(stream, cancellationToken: cancellationToken);
            return json.RootElement.TryGetProperty("error", out var error) && error.ValueKind == JsonValueKind.Object
                && error.TryGetProperty("code", out var code) && code.GetString() is { Length: > 0 and <= 64 } value
                && value.All(c => char.IsAsciiLetterUpper(c) || char.IsAsciiDigit(c) || c == '_') ? value : null;
        }
        catch (JsonException) { return null; }
    }

    private Uri? RequestUri(string path) => http.BaseAddress is null ? null : new Uri(http.BaseAddress, path);

    public void Dispose() { if (ownsHttp) http.Dispose(); }

    private static bool ValidSlug(string value) => value is { Length: > 0 and <= 80 }
        && Regex.IsMatch(value, "^[a-z0-9]+(-[a-z0-9]+)*$", RegexOptions.CultureInvariant);

    private static bool ValidPackage(ModpackDefinition package)
    {
        static bool Text(string? value, int max, bool allowEmpty = false) => value is not null && value.Length <= max
            && (allowEmpty || !string.IsNullOrWhiteSpace(value)) && !value.Any(char.IsControl);
        if (!Text(package.GameId, 80) || !Regex.IsMatch(package.GameId, "^[a-z0-9]+(-[a-z0-9]+)*$", RegexOptions.CultureInvariant) ||
            !Text(package.Name, 100) || !Text(package.Description, 4000, true) || package.Items is not { Count: > 0 and <= 500 } ||
            package.Items.Select(item => item.Name).Distinct(StringComparer.Ordinal).Count() != package.Items.Count)
            return false;

        foreach (var item in package.Items)
        {
            if (!Text(item.Name, 160) || !Text(item.Version, 100) || item.Dependencies is null || item.Dependencies.Count > 100 ||
                item.Dependencies.Any(dependency => !Text(dependency, 160))) return false;
            bool valid = item.Source switch
            {
                // The editor keeps the package page as Link; the snapshot never sends it for this source.
                "thunderstore" => Guid.TryParse(item.ModId, out _) && item.Repository is null && item.Tag is null && item.AssetId is null && item.ManualPath is null,
                // The server resolves the artifact from its own catalog; the item only pins the
                // name/version and optionally the external id (PAK-103 contract).
                "susmodder" => (item.ModId is null || Text(item.ModId, 100)) && item.Repository is null && item.Tag is null
                    && item.AssetId is null && item.Sha256 is null && item.ManualPath is null,
                "github" => item.ModId is null && item.Repository is { Length: <= 200 } repo &&
                    Regex.IsMatch(repo, "^[A-Za-z0-9_.-]+/[A-Za-z0-9_.-]+$", RegexOptions.CultureInvariant) &&
                    Text(item.Tag, 100) && Text(item.AssetId, 200) && item.ManualPath is null
                    && (item.Sha256 is null || Regex.IsMatch(item.Sha256, "^[a-fA-F0-9]{64}$", RegexOptions.CultureInvariant)),
                "nexus" => item.ModId is null && item.Repository is null && item.Tag is null && item.AssetId is null &&
                    Uri.TryCreate(item.Link, UriKind.Absolute, out var uri) && uri.Scheme == Uri.UriSchemeHttps && Text(item.ManualPath, 500),
                _ => false
            };
            if (!valid) return false;
        }
        return true;
    }

    private void SaveDetailCache(string slug, ModpackDefinition pack)
    {
        Directory.CreateDirectory(cacheDirectory);
        var path = Path.Combine(cacheDirectory, "detail-" + slug + ".json");
        var temp = path + ".tmp";
        File.WriteAllText(temp, JsonSerializer.Serialize(pack, JsonOptions));
        File.Move(temp, path, overwrite: true);
    }

    private ModpackDefinition? LoadDetailCache(string slug)
    {
        try
        {
            var cached = JsonSerializer.Deserialize<ModpackDefinition>(File.ReadAllText(Path.Combine(cacheDirectory, "detail-" + slug + ".json")), JsonOptions);
            // Cached files written by older builds could still carry a server-side archive path.
            if (cached is { IsPublic: true }) foreach (var item in cached.Items ??= []) item.ManualPath = null;
            return cached;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException) { return null; }
    }

    private void SaveCache(string game, string? query, string? cursor, ModpackSearchPage page)
    {
        Directory.CreateDirectory(cacheDirectory);
        var path = CachePath(game, query, cursor);
        var temp = path + ".tmp";
        File.WriteAllText(temp, JsonSerializer.Serialize(page, JsonOptions));
        File.Move(temp, path, overwrite: true);
    }

    private ModpackSearchPage? LoadCache(string game, string? query, string? cursor)
    {
        try { return JsonSerializer.Deserialize<ModpackSearchPage>(File.ReadAllText(CachePath(game, query, cursor)), JsonOptions); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException) { return null; }
    }

    private string CachePath(string game, string? query, string? cursor)
    {
        var key = Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(
            System.Text.Encoding.UTF8.GetBytes($"{game}\\n{query?.Trim()}\\n{cursor}")));
        return Path.Combine(cacheDirectory, key + ".json");
    }

    private static ModpackDefinition ParseSearch(JsonElement element) => new()
    {
        Id = GetString(element, "slug") ?? Guid.NewGuid().ToString("N"),
        Slug = GetString(element, "slug"),
        Name = GetString(element, "name") ?? "",
        Author = GetString(element, "author") ?? "",
        Description = GetString(element, "description") ?? "",
        GameId = GetString(element, "gameId") ?? "",
        Version = GetInt(element, "latestVersion")?.ToString(System.Globalization.CultureInfo.InvariantCulture) ?? "1",
        PublicVersion = GetInt(element, "latestVersion"), IsPublic = true
    };

    private static ModpackDefinition ParseDetail(JsonElement element)
    {
        var pack = ParseSearch(element);
        pack.Game = element.TryGetProperty("snapshot", out var pinned) && pinned.ValueKind == JsonValueKind.Object ? ParsePin(pinned) : null;
        pack.Version = GetInt(element, "version")?.ToString(System.Globalization.CultureInfo.InvariantCulture) ?? pack.Version;
        pack.PublicVersion = GetInt(element, "version");
        if (!element.TryGetProperty("snapshot", out var snapshot) || !snapshot.TryGetProperty("items", out var items)
            || items.ValueKind != JsonValueKind.Array) return pack;
        var required = items.EnumerateArray().SelectMany(i => i.TryGetProperty("dependencies", out var deps) && deps.ValueKind == JsonValueKind.Array
            ? deps.EnumerateArray().Where(d => d.ValueKind == JsonValueKind.String).Select(d => d.GetString()!) : [])
            .ToHashSet(StringComparer.Ordinal);
        pack.Items = items.EnumerateArray().Select(item => new ModpackMod
        {
            Name = GetString(item, "modName") ?? "",
            Version = GetString(item, "modVersion") ?? "",
            Source = GetString(item, "source") ?? "thunderstore",
            ModId = GetString(item, "modId"), Repository = GetString(item, "repo"),
            Tag = GetString(item, "tag"), AssetId = GetString(item, "assetId"),
            // Trust boundary (PAK review W1): manualPath is a path on the publishing user's disk.
            // It is never read from server data; the local user must point the archive again.
            Link = GetString(item, "link"),
            Required = required.Contains(GetString(item, "modName") ?? ""),
            Dependencies = item.TryGetProperty("dependencies", out var dependencies) && dependencies.ValueKind == JsonValueKind.Array
                ? dependencies.EnumerateArray().Where(d => d.ValueKind == JsonValueKind.String).Select(d => d.GetString()!).ToList() : []
        }).ToList();
        return pack;
    }

    // PAK-154: the snapshot's game build, when the server stored one. Only numeric Steam ids are kept.
    private static ModpackGamePin? ParsePin(JsonElement snapshot)
    {
        if (!snapshot.TryGetProperty("game", out var game) || game.ValueKind != JsonValueKind.Object) return null;
        if (GetString(game, "store") == "epic")
        {
            // An Epic pin names the manifest file(s) of the version and optionally their SHA-256.
            if (!game.TryGetProperty("manifests", out var files) || files.ValueKind != JsonValueKind.Array) return null;
            var manifests = files.EnumerateArray().Select(f => f.ValueKind == JsonValueKind.String ? f.GetString() : null).ToList();
            if (manifests.Count == 0 || manifests.Any(m => m is null || !Regex.IsMatch(m, "^[a-f0-9]{32}_[0-9.]+\\.manifest$", RegexOptions.CultureInvariant)))
                return null;
            List<string>? hashes = null;
            if (game.TryGetProperty("manifestSha256", out var sums) && sums.ValueKind == JsonValueKind.Array)
            {
                hashes = sums.EnumerateArray().Select(h => h.ValueKind == JsonValueKind.String ? h.GetString() ?? "" : "").ToList();
                if (hashes.Count != manifests.Count || hashes.Any(h => !Regex.IsMatch(h, "^[a-fA-F0-9]{64}$", RegexOptions.CultureInvariant))) hashes = null;
            }
            return new ModpackGamePin("epic", "", [], manifests!, hashes);
        }
        if (GetString(game, "store") is not { } store || GetString(game, "buildId") is not { } build || !build.All(char.IsAsciiDigit)
            || !game.TryGetProperty("depots", out var depots) || depots.ValueKind != JsonValueKind.Array) return null;
        var list = new List<ModpackDepotPin>();
        foreach (var depot in depots.EnumerateArray())
        {
            if (GetString(depot, "id") is not { } id || GetString(depot, "manifestId") is not { } manifest
                || id.Length == 0 || manifest.Length == 0 || !id.All(char.IsAsciiDigit) || !manifest.All(char.IsAsciiDigit)) return null;
            list.Add(new ModpackDepotPin(id, manifest));
        }
        return list.Count == 0 ? null : new ModpackGamePin(store, build, list);
    }

    private static string? GetString(JsonElement element, string name) =>
        element.TryGetProperty(name, out var property) && property.ValueKind == JsonValueKind.String ? property.GetString() : null;
    private static int? GetInt(JsonElement element, string name) =>
        element.TryGetProperty(name, out var property) && property.TryGetInt32(out var value) ? value : null;

    private static Uri EnsureEndpoint(string endpoint)
    {
        if (!Uri.TryCreate(endpoint, UriKind.Absolute, out var uri) || uri.Scheme is not ("http" or "https"))
            throw new UriFormatException("A valid HTTP or HTTPS catalog endpoint is required.");
        return uri;
    }
}
