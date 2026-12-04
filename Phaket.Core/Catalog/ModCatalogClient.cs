using System.Text.Json;
using Microsoft.Data.Sqlite;
using Org.BouncyCastle.Crypto.Parameters;
using Org.BouncyCastle.Crypto.Signers;
using Phaket.Core.Omrl;

namespace Phaket.Core.Catalog;

public sealed record ThunderstoreVersion(string VersionNumber, string FullName, string DownloadUrl,
    long? FileSize, DateTimeOffset DateCreated, IReadOnlyList<string> Dependencies, bool IsActive = true,
    // SusModder catalog fields (PAK-95); all optional so Thunderstore records and
    // older caches deserialize unchanged.
    IReadOnlyList<ModArtifact>? Artifacts = null,
    string? Packaging = null,
    string? AmongVersion = null,
    string? Arch = null,
    string? Source = null,
    string? Sha256 = null,
    // Server-reported availability (PAK-101). Thunderstore and older caches carry none.
    string? Availability = null)
{
    // A version the source no longer serves: no usable download target. A version with an
    // artifacts list is usable only when one artifact has a non-empty https URL plus either
    // the declared sha256 the installer verifies or, for Thunderstore, a declared size; a
    // placeholder row must not look installable.
    [System.Text.Json.Serialization.JsonIgnore]
    public bool IsUnavailable => string.Equals(Availability, "unavailable", StringComparison.OrdinalIgnoreCase)
        || (Artifacts is { Count: > 0 } ? !Artifacts.Any(IsUsableArtifact) : string.IsNullOrWhiteSpace(DownloadUrl));

    // PAK-126: the Thunderstore v1 API publishes no sha256, so the server writes artifacts
    // with sha256=null. Such an artifact is still installable: the downloader enforces the
    // declared size, the ZIP signature is validated, the plan warns
    // THUNDERSTORE_HASH_UNVERIFIED and the registry records ArtifactIntegrity=unverified.
    // This only trusts the Thunderstore source; any other hash-less artifact stays unusable.
    private static bool IsUsableArtifact(ModArtifact artifact) =>
        !string.IsNullOrWhiteSpace(artifact.Url)
        && Uri.TryCreate(artifact.Url, UriKind.Absolute, out var uri) && uri.Scheme == Uri.UriSchemeHttps
        && (!string.IsNullOrWhiteSpace(artifact.Sha256)
            || (string.Equals(artifact.Source, "thunderstore", StringComparison.OrdinalIgnoreCase)
                && artifact.SizeBytes is > 0));
    [System.Text.Json.Serialization.JsonIgnore] public bool IsAvailable => !IsUnavailable;
}
public sealed record ThunderstoreMod(string Id, string GameId, string Namespace, string Name, string FullName,
    string Description, string Owner, string PackageUrl, string? IconUrl, bool IsDeprecated,
    DateTimeOffset DateUpdated, ThunderstoreVersion Latest,
    string? License = null, bool? RepoAvailable = null,
    // SusModder catalog fields sent at mod level (PAK-101); Thunderstore records leave them null.
    string? Packaging = null, string? AmongVersion = null, string? Source = null, string? ExternalId = null)
{
    // Catalog badges and details (PAK-101): display keys stay language-independent.
    [System.Text.Json.Serialization.JsonIgnore]
    public string SourceKey => string.IsNullOrWhiteSpace(Source) ? "Catalog.Source.thunderstore" : "Catalog.Source." + Source;
    [System.Text.Json.Serialization.JsonIgnore] public bool HasLicense => !string.IsNullOrWhiteSpace(License);
    [System.Text.Json.Serialization.JsonIgnore] public bool HasNoLicense => !HasLicense;
    [System.Text.Json.Serialization.JsonIgnore] public bool RepoUnavailable => RepoAvailable == false;
    [System.Text.Json.Serialization.JsonIgnore] public bool IsFullPackage => Packaging == "full";
    [System.Text.Json.Serialization.JsonIgnore]
    public string PackagingKey => Packaging switch { "full" => "Packaging.Full", "dll" => "Packaging.Dll", _ => "" };
    [System.Text.Json.Serialization.JsonIgnore] public bool HasPackaging => PackagingKey.Length > 0;
    [System.Text.Json.Serialization.JsonIgnore] public bool FollowsToU => string.Equals(AmongVersion, "ToU", StringComparison.OrdinalIgnoreCase);
    [System.Text.Json.Serialization.JsonIgnore] public bool HasPinnedAmongVersion => !string.IsNullOrWhiteSpace(AmongVersion) && !FollowsToU;
}

// One downloadable variant of a mod version. Stores/arch narrow which
// installation facts the artifact may serve; null/empty means "any".
public sealed record ModArtifact(string Url, string? Arch = null, IReadOnlyList<string>? Stores = null,
    string? Sha256 = null, long? SizeBytes = null, string? Source = null, string? AssetName = null);
public sealed record ModIndexPage(long Revision, DateTimeOffset GeneratedAt,
    IReadOnlyList<ThunderstoreMod> Mods, string? NextCursor);
// PAK-97: upstream SusModder full×dll pair status as the server serves it (F, W, NT, NW).
public sealed record ModCompatibility(string FullId, string DllId, string Status);
public sealed record ThunderstoreModDetails(ThunderstoreMod Mod, IReadOnlyList<ThunderstoreVersion> Versions,
    DateTimeOffset FetchedAt);

public sealed class ModCatalogStore : IDisposable
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);
    private readonly SqliteConnection db;
    public static string PathForEndpoint(string directory, Uri endpoint)
    {
        ArgumentNullException.ThrowIfNull(endpoint);
        if (!endpoint.IsAbsoluteUri || (endpoint.Scheme != Uri.UriSchemeHttp && endpoint.Scheme != Uri.UriSchemeHttps) || !string.IsNullOrEmpty(endpoint.UserInfo))
            throw new ArgumentException("An absolute HTTP endpoint without credentials is required.", nameof(endpoint));
        var hash = System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(endpoint.AbsoluteUri));
        return Path.Combine(directory, "mods-" + Convert.ToHexStringLower(hash) + ".sqlite");
    }
    public ModCatalogStore(string path)
    {
        var dir = Path.GetDirectoryName(Path.GetFullPath(path))!;
        Directory.CreateDirectory(dir);
        // Same busy wait as CatalogStore: the mod cache and the build registry share one
// file, and a concurrent writer must not surface as a raw "database is locked".
        db = new SqliteConnection($"Data Source={path};Pooling=False;Default Timeout=5"); db.Open();
        // The `data` JSON is the row schema: optional catalog fields (PAK-95:
        // packaging, amongVersion, arch, artifacts, license) need no ALTER TABLE,
        // and caches written before them deserialize with nulls.
        using var cmd = db.CreateCommand();
        cmd.CommandText = "CREATE TABLE IF NOT EXISTS mods(id TEXT PRIMARY KEY, game_id TEXT NOT NULL, full_name TEXT NOT NULL, data TEXT NOT NULL); CREATE TABLE IF NOT EXISTS mod_meta(key TEXT PRIMARY KEY,value TEXT NOT NULL); CREATE TABLE IF NOT EXISTS mod_details(id TEXT PRIMARY KEY,data TEXT NOT NULL,fetched_at TEXT NOT NULL); CREATE TABLE IF NOT EXISTS mod_compat(game_id TEXT NOT NULL, full_id TEXT NOT NULL, dll_id TEXT NOT NULL, status TEXT NOT NULL, PRIMARY KEY(game_id, full_id, dll_id));";
        cmd.ExecuteNonQuery();
    }
    internal string LockPath
    {
        get
        {
            var source = db.DataSource;
            if (string.IsNullOrWhiteSpace(source) || source == ":memory:" || source.StartsWith("file:", StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException("Catalog synchronization requires a file-backed database.");
            return Path.GetFullPath(source) + ".lock";
        }
    }
    public long Revision => long.TryParse(Meta("revision"), out var n) ? n : 0;
    internal long GameRevision(string gameId) => long.TryParse(Meta($"rev:{gameId}"), out var n) ? n : 0;
    // PAK-157: the games with a mod catalog come from the definitions, not from literals.
    internal static IReadOnlyList<string> CatalogGames => GameDefinitionLoader.LoadShipped()
        .Where(g => g.Sources?.Thunderstore is not null).Select(g => g.Slug).ToArray();
    internal long DeltaCursor => CatalogGames.Select(GameRevision).DefaultIfEmpty(0).Min();
    // The newest revision this cache has seen; a server cannot honestly answer below it.
    internal long NewestRevision => CatalogGames.Select(GameRevision).DefaultIfEmpty(0).Max();
    public DateTimeOffset? LastSync => DateTimeOffset.TryParse(Meta("lastSync"), out var d) ? d : null;
    public DateTimeOffset? GameLastSync(string gameId) => DateTimeOffset.TryParse(Meta($"lastSync:{gameId}"), out var d) ? d : null;
    public string? ETag => Meta("etag");
    internal bool HasSnapshot(string gameId) => Meta($"snapshotted:{gameId}") == "true";
    internal string? GameETag(string gameId) => Meta($"etag:{gameId}");
    private static void SetSynced(SqliteConnection db, SqliteTransaction tx, string gameId) { var now=DateTimeOffset.UtcNow.ToString("O"); Set(db,tx,"lastSync",now); Set(db,tx,$"lastSync:{gameId}",now); }
    internal void MarkSynced(string gameId) { using var tx=db.BeginTransaction(); SetSynced(db,tx,gameId); tx.Commit(); }
    private string? Meta(string key) { using var c=db.CreateCommand(); c.CommandText="SELECT value FROM mod_meta WHERE key=$k"; c.Parameters.AddWithValue("$k",key); return c.ExecuteScalar() as string; }
    private static void Set(SqliteConnection db, SqliteTransaction tx, string key, string value) { using var c=db.CreateCommand(); c.Transaction=tx; c.CommandText="INSERT INTO mod_meta VALUES($k,$v) ON CONFLICT(key) DO UPDATE SET value=excluded.value"; c.Parameters.AddWithValue("$k",key); c.Parameters.AddWithValue("$v",value); c.ExecuteNonQuery(); }
    public IReadOnlyList<ThunderstoreMod> GetMods(string gameId) { using var c=db.CreateCommand(); c.CommandText="SELECT data FROM mods WHERE game_id=$g ORDER BY full_name"; c.Parameters.AddWithValue("$g",gameId); using var r=c.ExecuteReader(); var items=new List<ThunderstoreMod>(); while(r.Read()) items.Add(JsonSerializer.Deserialize<ThunderstoreMod>(r.GetString(0), JsonOptions)!); return items; }
    // PAK-97: raw matrix rows for the game; an absent pair means "unknown", never "untested".
    public IReadOnlyList<ModCompatibility> GetCompatibility(string gameId) { using var c=db.CreateCommand(); c.CommandText="SELECT full_id,dll_id,status FROM mod_compat WHERE game_id=$g ORDER BY full_id,dll_id"; c.Parameters.AddWithValue("$g",gameId); using var r=c.ExecuteReader(); var items=new List<ModCompatibility>(); while(r.Read()) items.Add(new(r.GetString(0),r.GetString(1),r.GetString(2))); return items; }
    internal void Replace(string gameId,IEnumerable<ThunderstoreMod> mods,long revision,string? etag,IEnumerable<ModCompatibility>? compatibility=null) { using var tx=db.BeginTransaction(); using(var c=db.CreateCommand()){c.Transaction=tx;c.CommandText="DELETE FROM mods WHERE game_id=$game";c.Parameters.AddWithValue("$game",gameId);c.ExecuteNonQuery();}
        // PAK-97: the matrix is replaced with the snapshot it belongs to; a page set that
        // carried no matrix clears the game's pairs rather than serving stale ones.
        using(var c=db.CreateCommand()){c.Transaction=tx;c.CommandText="DELETE FROM mod_compat WHERE game_id=$game";c.Parameters.AddWithValue("$game",gameId);c.ExecuteNonQuery();}
        foreach(var pair in compatibility ?? []) using(var c=db.CreateCommand()){c.Transaction=tx;c.CommandText="INSERT OR REPLACE INTO mod_compat VALUES($game,$full,$dll,$status)";c.Parameters.AddWithValue("$game",gameId);c.Parameters.AddWithValue("$full",pair.FullId);c.Parameters.AddWithValue("$dll",pair.DllId);c.Parameters.AddWithValue("$status",pair.Status);c.ExecuteNonQuery();}
        foreach(var m in mods) Upsert(m,tx); Set(db,tx,"revision",revision.ToString()); Set(db,tx,$"rev:{gameId}",revision.ToString()); if(etag is not null) { Set(db,tx,"etag",etag); Set(db,tx,$"etag:{gameId}",etag); } Set(db,tx,$"snapshotted:{gameId}","true"); SetSynced(db,tx,gameId); tx.Commit(); }
    internal void Apply(string gameId,IEnumerable<ThunderstoreMod> mods,IEnumerable<string> tombstones,long revision) { using var tx=db.BeginTransaction(); foreach(var id in tombstones){using var c=db.CreateCommand();c.Transaction=tx;c.CommandText="DELETE FROM mods WHERE id=$id";c.Parameters.AddWithValue("$id",id);c.ExecuteNonQuery();} foreach(var m in mods) Upsert(m,tx); Set(db,tx,"revision",revision.ToString()); foreach(var game in CatalogGames) Set(db,tx,"rev:"+game,revision.ToString()); SetSynced(db,tx,gameId); tx.Commit(); }
    private void Upsert(ThunderstoreMod m,SqliteTransaction tx) { using var c=db.CreateCommand(); c.Transaction=tx;c.CommandText="INSERT INTO mods VALUES($id,$game,$name,$data) ON CONFLICT(id) DO UPDATE SET game_id=excluded.game_id,full_name=excluded.full_name,data=excluded.data"; c.Parameters.AddWithValue("$id",m.Id);c.Parameters.AddWithValue("$game",m.GameId);c.Parameters.AddWithValue("$name",m.FullName);c.Parameters.AddWithValue("$data",JsonSerializer.Serialize(m, JsonOptions));c.ExecuteNonQuery(); }
    internal ThunderstoreModDetails? GetDetails(string id) { using var c=db.CreateCommand(); c.CommandText="SELECT data,fetched_at FROM mod_details WHERE id=$id"; c.Parameters.AddWithValue("$id",id); using var r=c.ExecuteReader(); return r.Read()? JsonSerializer.Deserialize<ThunderstoreModDetails>(r.GetString(0), JsonOptions)! with { FetchedAt=DateTimeOffset.Parse(r.GetString(1)) }:null; }
    internal void SaveDetails(string id,ThunderstoreModDetails value) { using var c=db.CreateCommand(); c.CommandText="INSERT INTO mod_details VALUES($id,$data,$at) ON CONFLICT(id) DO UPDATE SET data=excluded.data,fetched_at=excluded.fetched_at"; c.Parameters.AddWithValue("$id",id); c.Parameters.AddWithValue("$data",JsonSerializer.Serialize(value, JsonOptions)); c.Parameters.AddWithValue("$at",value.FetchedAt.ToString("O")); c.ExecuteNonQuery(); }
    public void Dispose()=>db.Dispose();
}

// PAK-51: whether a catalog response carried a signature this client trusts. "Unverified"
// means the server answered without signature headers (no key configured) — accepted for
// backward compatibility, never presented as publisher identity.
public enum CatalogTrust { Unverified, Verified }

public sealed record CatalogSyncResult(CatalogTrust Trust);

// PAK-51 (model A, PAK-83 DeviceKeyStore pattern): the server signs the raw body of
// GET /mods/index and GET /mods/changes with Ed25519 over SHA-256; the key id is
// hex(SHA-256(public key))[0..16]. The key list from /catalog/signing-keys is NOT signed,
// so it is never a trust source: only these built-in keys are.
public static class ModCatalogSigning
{
    // Base64 Ed25519 public keys shipped with the client (bootstrap trust).
    private static readonly Dictionary<string, byte[]> TrustedKeys = Trusted().ToDictionary(k => k.Id, k => k.Key, StringComparer.Ordinal);

    // The server's signing key (id b74f003e4f847548, created 2026-11-26). Its public half was
    // checked against the seed the server signs with, not taken from the unsigned key list.
    // Since the server started signing, a client without it refused every catalog sync
    // (CATALOG_SIGNATURE_UNKNOWN_KEY) and no mod could be installed. A rotation ships the new
    // key here (README: rotation = new key signed by the old one; revocation = a new release).
    private const string ServerKey2026 = "6U6rB9mtXgKYsZFGm/u4hf74VW5sK9fAcYWja1u9TYI=";

    // Production api.phaket.app signs with its own key (id 0934e43466fdd898, created 2026-11-30 on
    // the VPS; the seed never left it). Stage keeps the key above, so both are bootstrap-trusted.
    private const string ProductionKey2026 = "dtFzfn4eI88WTqw3/BTFkE7ly9xTAeYPpYc888PlHWk=";

    private static IEnumerable<(string Id, byte[] Key)> Trusted()
    {
        foreach (var encoded in new[] { ServerKey2026, ProductionKey2026 })
        {
            var key = Convert.FromBase64String(encoded);
            yield return (KeyIdOf(key), key);
        }
    }

    // Test hook: registers a throwaway key for the process so signature paths run against a
    // local stub without shipping a real key.
    internal static void AddTrustedKeyForTests(byte[] publicKey) => TrustedKeys[KeyIdOf(publicKey)] = publicKey;

    // Same derivation as the server: lowercase hex of SHA-256(public key), first 16 chars.
    public static string KeyIdOf(byte[] publicKey) =>
        Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(publicKey))[..16];

    // PAK-153: every catalog answer of a real server must be signed; an answer without signature
    // headers is accepted (as Unverified) only from a development host, never from the internet.
    // What the server signs in V2: its Request.Path (decoded) followed by the raw query string.
    public static string? SignedTarget(Uri? uri) => uri is null ? null : Uri.UnescapeDataString(uri.AbsolutePath) + uri.Query;

    public static bool RequiresSignature(Uri uri) =>
        !(uri.IsLoopback || uri.Host.EndsWith(".test", StringComparison.OrdinalIgnoreCase)
            || uri.Host.EndsWith(".localhost", StringComparison.OrdinalIgnoreCase)
            || string.Equals(uri.Host, "localhost", StringComparison.OrdinalIgnoreCase));

    // V2 (body bound to the request path and query) wins when present; V1 covers the body alone.
    // No header at all: refused when the answer had to be signed, else Unverified. Exactly one of
    // signature/key id, an unknown key or a bad signature throws (fail closed).
    public static CatalogTrust Verify(CatalogResponse response)
    {
        if (!string.IsNullOrEmpty(response.SignatureV2) && response.PathAndQuery is { } pathAndQuery)
            return VerifyV2(response.Body, pathAndQuery, response.SignatureV2, response.KeyId);
        if (string.IsNullOrEmpty(response.Signature) && string.IsNullOrEmpty(response.KeyId) && response.SignatureRequired)
            throw new PhaketException(ErrorCodes.CatalogSignatureMissing);
        return Verify(response.Body, response.Signature, response.KeyId);
    }

    // An HTTP answer read outside the catalog transport (public packages): same rule, same keys.
    public static CatalogTrust Verify(HttpResponseMessage response, string body, Uri? requestUri = null)
    {
        var uri = requestUri ?? response.RequestMessage?.RequestUri;
        string? Header(string name) => response.Headers.TryGetValues(name, out var values) ? values.FirstOrDefault() : null;
        return Verify(new CatalogResponse((int)response.StatusCode, null, body, Header("X-Phaket-Signature"), Header("X-Phaket-Key-Id"),
            Header("X-Phaket-Signature-V2"), SignedTarget(uri), uri is null || RequiresSignature(uri)));
    }

    public static CatalogTrust Verify(string? body, string? signature, string? keyId)
    {
        if (string.IsNullOrEmpty(signature) && string.IsNullOrEmpty(keyId)) return CatalogTrust.Unverified;
        if (string.IsNullOrEmpty(signature) || string.IsNullOrEmpty(keyId)) throw new PhaketException(ErrorCodes.CatalogSignatureInvalid);
        // An unknown key id is the reported failure even when the signature is also malformed.
        if (!TrustedKeys.TryGetValue(keyId, out var publicKey))
            throw new PhaketException(ErrorCodes.CatalogSignatureUnknownKey, ("keyId", keyId));
        if (body is not null && VerifySignature(publicKey, body, signature)) return CatalogTrust.Verified;
        throw new PhaketException(ErrorCodes.CatalogSignatureInvalid);
    }

    private static CatalogTrust VerifyV2(string? body, string pathAndQuery, string signature, string? keyId)
    {
        if (string.IsNullOrEmpty(keyId)) throw new PhaketException(ErrorCodes.CatalogSignatureInvalid);
        if (!TrustedKeys.TryGetValue(keyId, out var publicKey))
            throw new PhaketException(ErrorCodes.CatalogSignatureUnknownKey, ("keyId", keyId));
        if (body is null) throw new PhaketException(ErrorCodes.CatalogSignatureInvalid);
        var message = $"GET\n{pathAndQuery}\n{Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(body)))}";
        try
        {
            var signer = new Ed25519Signer();
            signer.Init(false, new Ed25519PublicKeyParameters(publicKey));
            var bytes = System.Text.Encoding.UTF8.GetBytes(message);
            signer.BlockUpdate(bytes, 0, bytes.Length);
            if (signer.VerifySignature(Convert.FromBase64String(signature))) return CatalogTrust.Verified;
        }
        catch (Exception ex) when (ex is FormatException or ArgumentException or Org.BouncyCastle.Crypto.CryptoException) { }
        throw new PhaketException(ErrorCodes.CatalogSignatureInvalid);
    }

    private static bool VerifySignature(byte[] publicKey, string body, string signature)
    {
        try
        {
            var signer = new Ed25519Signer();
            signer.Init(false, new Ed25519PublicKeyParameters(publicKey));
            var message = System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(body));
            signer.BlockUpdate(message, 0, message.Length);
            return signer.VerifySignature(Convert.FromBase64String(signature));
        }
        catch (Exception ex) when (ex is FormatException or ArgumentException or Org.BouncyCastle.Crypto.CryptoException)
        { return false; /* malformed signature is a bad signature, not a crash */ }
    }
}

public sealed class ModCatalogClient(ICatalogTransport transport, ModCatalogStore store)
{
    public ModCatalogStore Store => store;
    public void ValidateEndpoint(string endpoint, string directory)
    {
        var expected = ModCatalogStore.PathForEndpoint(directory, new Uri(endpoint, UriKind.Absolute));
        if (!string.Equals(Path.GetFullPath(expected), Path.GetFullPath(store.LockPath[..^5]), OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal))
            throw new ArgumentException("Catalog store does not match endpoint.", nameof(endpoint));
        if (transport is HttpCatalogTransport http && (http.BaseAddress is null || ModCatalogStore.PathForEndpoint(directory, http.BaseAddress) != expected))
            throw new ArgumentException("Catalog transport does not match endpoint.", nameof(endpoint));
    }
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    public CatalogSyncResult? LastResult { get; private set; }

    // A revision that is not newer than the cached one means a replayed or stale answer:
    // installing from it would silently roll mods back.
    private void RequireFresh(long revision) { if (revision <= store.DeltaCursor)
        throw new PhaketException(ErrorCodes.CatalogRevisionStale, ("revision", revision.ToString(System.Globalization.CultureInfo.InvariantCulture)), ("cached", store.DeltaCursor.ToString(System.Globalization.CultureInfo.InvariantCulture))); }
    public async Task<ThunderstoreModDetails> GetModAsync(string id,CancellationToken cancellationToken=default)
    {
        if(string.IsNullOrWhiteSpace(id)) throw new ArgumentException("Mod id is required",nameof(id));
        CatalogResponse response;
        try { response=await transport.GetAsync($"/mods/{Uri.EscapeDataString(id)}",null,cancellationToken); }
        catch(HttpRequestException)
        {
            var offline=store.GetDetails(id);
            if(offline is not null) return offline;
            throw new HttpRequestException("MOD_DETAILS_UNAVAILABLE");
        }
        if(response.StatusCode==200 && response.Body is not null)
        {
            // PAK-153: the versions, download URLs and hashes an install takes come from here, so
            // this answer is verified like the index before anything of it is cached or used.
            ModCatalogSigning.Verify(response);
            using var doc=JsonDocument.Parse(response.Body); var root=doc.RootElement;
            var mod=root.GetProperty("mod").Deserialize<ThunderstoreMod>(JsonOptions)!;
            var versions=root.GetProperty("versions").Deserialize<IReadOnlyList<ThunderstoreVersion>>(JsonOptions)!;
            var value=new ThunderstoreModDetails(mod,versions,DateTimeOffset.UtcNow); store.SaveDetails(id,value); return value;
        }
        if(response.StatusCode==404) throw new HttpRequestException("MOD_NOT_FOUND",null, System.Net.HttpStatusCode.NotFound);
        var cached=store.GetDetails(id);
        if(cached is not null) return cached;
        throw new HttpRequestException("MOD_DETAILS_UNAVAILABLE");
    }
    public Task SyncAsync(string gameId, CancellationToken cancellationToken = default) => SyncAsync(gameId, false, cancellationToken);

    public async Task SyncAsync(string gameId, bool useFreshSnapshot, CancellationToken cancellationToken = default)
    {
        if (!ModCatalogStore.CatalogGames.Contains(gameId, StringComparer.Ordinal)) throw new ArgumentException("Unsupported game id", nameof(gameId));
        FileStream handle;
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            try { handle = new FileStream(store.LockPath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None); break; }
            catch (IOException ex) when ((ex.HResult & 0xffff) is 32 or 11)
            {
                await Task.Delay(TimeSpan.FromMilliseconds(100), cancellationToken);
            }
        }
        using (handle)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var now = DateTimeOffset.UtcNow;
            if (useFreshSnapshot && store.HasSnapshot(gameId) && store.GameLastSync(gameId) is { } last && last <= now && now - last <= TimeSpan.FromMinutes(5))
            {
                LastResult = null; // Persisted sync metadata does not preserve signature trust.
                return;
            }
            LastResult = await SyncCore(gameId, cancellationToken);
        }
    }

    private async Task<CatalogSyncResult> SyncCore(string gameId,CancellationToken cancellationToken)
    {
        if(!ModCatalogStore.CatalogGames.Contains(gameId, StringComparer.Ordinal)) throw new ArgumentException("Unsupported game id",nameof(gameId));
        if(!store.HasSnapshot(gameId)) return await Snapshot(gameId,cancellationToken);
        var rev=store.DeltaCursor;
        var delta=await transport.GetAsync($"/mods/changes?since={rev}",null,cancellationToken);
        if(delta.StatusCode==410) return await Snapshot(gameId,cancellationToken);
        if(delta.StatusCode==200 && delta.Body is not null)
        {
            // The signature is checked before the body is parsed or written: a forged or
            // stale delta never reaches the cache, and the last good snapshot stays intact.
            var trust=ModCatalogSigning.Verify(delta);
            // shortcut: /mods/changes carries no compatibility matrix (PAK-97 contract), so the
            // matrix refreshes only on a full snapshot; a status change waits for the next
            // incremental full refresh/etag miss. Add a matrix field to changes to close it.
            using var doc=JsonDocument.Parse(delta.Body); var root=doc.RootElement;
            if(root.GetProperty("reset").GetBoolean()) return await Snapshot(gameId,cancellationToken);
            // A delta may leave other games' revisions behind, so freshness is checked per game.
            var revision=root.GetProperty("revision").GetInt64();
            // "Nothing new since the newest revision we hold" is the normal answer for an unchanged catalog;
            // with no changes there is nothing to roll back, so it is up to date, not stale.
            if(revision==store.NewestRevision && revision==store.GameRevision(gameId) && root.GetProperty("changes").GetArrayLength()==0)
            { store.MarkSynced(gameId); return new(trust); }
            if(revision<=store.GameRevision(gameId))
                throw new PhaketException(ErrorCodes.CatalogRevisionStale,("revision",revision.ToString(System.Globalization.CultureInfo.InvariantCulture)),("cached",store.GameRevision(gameId).ToString(System.Globalization.CultureInfo.InvariantCulture)));
            var upserts=new List<ThunderstoreMod>(); var deleted=new List<string>();
            foreach(var item in root.GetProperty("changes").EnumerateArray())
                if(item.GetProperty("op").GetString()=="tombstone") deleted.Add(item.GetProperty("id").GetString()!);
                else upserts.Add(item.GetProperty("mod").Deserialize<ThunderstoreMod>(JsonOptions)!);
            store.Apply(gameId,upserts,deleted,revision); return new(trust);
        }
        throw new HttpRequestException($"mod catalog sync failed: {delta.StatusCode}");
    }
    private async Task<CatalogSyncResult> Snapshot(string gameId,CancellationToken ct)
    {
        string? cursor=null,etag=null; long revision=0; var all=new List<ThunderstoreMod>();
        // PAK-97: pairs arrive once per full index (the contract has no separate matrix
        // endpoint); every page repeats or extends them, so later pages win per pair.
        var compatibility=new Dictionary<(string Full,string Dll),ModCompatibility>();
        // PAK-128: the server allows 500 rows per page; 100 pages were ~5x the requests
        // needed and tripped the per-IP limiter (429) during a full sync.
        // Every signed page must verify; one unsigned page makes the whole sync unverified.
        var trust=CatalogTrust.Verified;
        do { var path=$"/mods/index?game={Uri.EscapeDataString(gameId)}&limit=500"+(cursor is null?"":$"&cursor={Uri.EscapeDataString(cursor)}"); var res=await transport.GetAsync(path,cursor is null?store.GameETag(gameId):null,ct);
            if(res.StatusCode==304 && cursor is null) { store.MarkSynced(gameId); return new(trust); } if(res.StatusCode!=200||res.Body is null) throw new HttpRequestException($"mod catalog snapshot failed: {res.StatusCode}");
            if(ModCatalogSigning.Verify(res)==CatalogTrust.Unverified) trust=CatalogTrust.Unverified;
            using var doc=JsonDocument.Parse(res.Body); var root=doc.RootElement; revision=root.GetProperty("revision").GetInt64(); etag=res.ETag;
            all.AddRange(root.GetProperty("mods").EnumerateArray().Select(x=>x.Deserialize<ThunderstoreMod>(JsonOptions)!)); cursor=root.TryGetProperty("nextCursor",out var next)&&next.ValueKind!=JsonValueKind.Null?next.GetString():null;
            if(root.TryGetProperty("compatibility",out var matrix)&&matrix.ValueKind==JsonValueKind.Array)
                foreach(var row in matrix.EnumerateArray())
                    if(row.TryGetProperty("fullId",out var full)&&row.TryGetProperty("dllId",out var dll)&&row.TryGetProperty("status",out var status)
                        && full.GetString() is { Length: > 0 } fullId && dll.GetString() is { Length: > 0 } dllId && status.GetString() is { Length: > 0 } raw)
                        compatibility[(fullId,dllId)]=new(fullId,dllId,raw);
        } while(cursor is not null);
        RequireFresh(revision);
        store.Replace(gameId,all,revision,etag,compatibility.Values);
        return new(trust);
    }
}
