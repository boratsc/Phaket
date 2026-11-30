using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Threading;
using Phaket.Core.Accounts;
using Phaket.Services;
using Phaket.ViewModels;
using Phaket.Views;
using Avalonia.Media.Imaging;

namespace Phaket.Tests;

public sealed class DeviceKeyTests
{
    private sealed class MemorySecretStore : ISecretStore
    {
        private readonly Dictionary<string, byte[]> values = new(StringComparer.Ordinal);
        public Task<byte[]?> GetAsync(string key, CancellationToken cancellationToken = default) =>
            Task.FromResult(values.TryGetValue(key, out var value) ? value.ToArray() : null);
        public Task SetAsync(string key, byte[] value, CancellationToken cancellationToken = default)
        {
            values[key] = value.ToArray();
            return Task.CompletedTask;
        }
        public Task DeleteAsync(string key, CancellationToken cancellationToken = default)
        {
            values.Remove(key);
            return Task.CompletedTask;
        }
    }

    private sealed record CapturedRequest(string Method, string Path, IReadOnlyDictionary<string, string> Headers, byte[] Body);

    // A key store that cannot be opened: every read fails, as a locked or missing secret store does.
    private sealed class UnavailableSecretStore : ISecretStore
    {
        public Task<byte[]?> GetAsync(string key, CancellationToken cancellationToken = default) =>
            throw new SecretStoreException("SECRET_STORE_LOCKED", "Magazyn jest zablokowany / The secret store is locked.");
        public Task SetAsync(string key, byte[] value, CancellationToken cancellationToken = default) =>
            throw new SecretStoreException("SECRET_STORE_LOCKED", "Magazyn jest zablokowany / The secret store is locked.");
        public Task DeleteAsync(string key, CancellationToken cancellationToken = default) =>
            throw new SecretStoreException("SECRET_STORE_LOCKED", "Magazyn jest zablokowany / The secret store is locked.");
    }

    private sealed class CaptureHandler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> respond,
        List<CapturedRequest>? requests = null) : HttpMessageHandler
    {
        public List<CapturedRequest> Requests { get; } = requests ?? [];
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            byte[] body = request.Content is null ? [] : await request.Content.ReadAsByteArrayAsync(cancellationToken);
            string path = request.RequestUri!.PathAndQuery;
            Requests.Add(new CapturedRequest(request.Method.Method, path,
                request.Headers.ToDictionary(header => header.Key, header => string.Join(",", header.Value), StringComparer.OrdinalIgnoreCase), body));
            return await respond(request, cancellationToken);
        }
    }

    [Fact]
    public async Task Canonical_request_and_fingerprint_match_server_vector()
    {
        var secretStore = new MemorySecretStore();
        await secretStore.SetAsync(DeviceKeyStore.SecretKey, new byte[32], cancellationToken: TestContext.Current.CancellationToken);
        var keys = new DeviceKeyStore(secretStore, Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"), "settings.json"));
        DevicePublicIdentity identity = await keys.GetPublicIdentityAsync(cancellationToken: TestContext.Current.CancellationToken);
        const string canonical = "POST\n/packages\n1000\nnonce-1234567890\nabc";
        Assert.Equal(canonical, DeviceKeySigner.BuildCanonical("post", "/packages", "1000", "nonce-1234567890", "abc"));

        byte[] signature = await keys.SignAsync(Encoding.UTF8.GetBytes(canonical), cancellationToken: TestContext.Current.CancellationToken);
        Assert.True(DeviceKeySigner.VerifyForTest(identity.PublicKey, signature, canonical));
        Assert.False(DeviceKeySigner.VerifyForTest(identity.PublicKey, signature, canonical + "changed"));
        Assert.Equal(Convert.ToHexStringLower(SHA256.HashData(identity.PublicKey))[..8], identity.Fingerprint);
    }

    [Fact]
    public async Task Signer_hashes_exact_body_uses_fresh_nonce_and_five_minute_window()
    {
        var store = new MemorySecretStore();
        await store.SetAsync(DeviceKeyStore.SecretKey, new byte[32], cancellationToken: TestContext.Current.CancellationToken);
        var keys = new DeviceKeyStore(store, Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"), "settings.json"));
        var signer = new DeviceKeySigner(keys);
        var first = new HttpRequestMessage(HttpMethod.Post, "https://api.example.test/packages?game=valheim")
        { Content = new ByteArrayContent(Encoding.UTF8.GetBytes("snapshot-body")) };
        var firstHeaders = await signer.SignAsync(first, cancellationToken: TestContext.Current.CancellationToken);
        var second = new HttpRequestMessage(HttpMethod.Post, "https://api.example.test/packages?game=valheim")
        { Content = new ByteArrayContent(Encoding.UTF8.GetBytes("snapshot-body")) };
        var secondHeaders = await signer.SignAsync(second, cancellationToken: TestContext.Current.CancellationToken);

        long now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        long timestamp = long.Parse(firstHeaders["X-Timestamp"], System.Globalization.CultureInfo.InvariantCulture);
        Assert.True(DeviceKeySigner.TimestampIsWithinWindow(timestamp, now));
        Assert.True(DeviceKeySigner.TimestampIsWithinWindow(1_000, 700));
        Assert.True(DeviceKeySigner.TimestampIsWithinWindow(1_000, 1_300));
        Assert.False(DeviceKeySigner.TimestampIsWithinWindow(1_000, 699));
        Assert.False(DeviceKeySigner.TimestampIsWithinWindow(1_000, 1_301));
        Assert.NotEqual(firstHeaders["X-Nonce"], secondHeaders["X-Nonce"]);
        Assert.Equal(32, firstHeaders["X-Nonce"].Length);
        Assert.All(firstHeaders["X-Nonce"], c => Assert.True(char.IsAsciiHexDigit(c)));

        DevicePublicIdentity identity = await keys.GetPublicIdentityAsync(cancellationToken: TestContext.Current.CancellationToken);
        string canonical = DeviceKeySigner.CreateCanonicalRepresentation("POST", "/packages?game=valheim",
            firstHeaders["X-Timestamp"], firstHeaders["X-Nonce"], Encoding.UTF8.GetBytes("snapshot-body"));
        byte[] signature = Convert.FromBase64String(firstHeaders["X-Signature"]);
        Assert.True(DeviceKeySigner.VerifyForTest(identity.PublicKey, signature, canonical));
    }

    [Fact]
    public async Task Device_key_roundtrips_through_secret_store_and_never_enters_settings_plaintext()
    {
        string root = TestAccounts.TempPath();
        Directory.CreateDirectory(root);
        try
        {
            string settings = Path.Combine(root, "settings.json");
            var secretStore = new ConsentFileStore(Path.Combine(root, "secrets"), true, "test-only-passphrase");
            var firstStore = new DeviceKeyStore(secretStore, settings);
            DevicePublicIdentity first = await firstStore.GetPublicIdentityAsync(cancellationToken: TestContext.Current.CancellationToken);
            await firstStore.SaveNickAsync("Test device", cancellationToken: TestContext.Current.CancellationToken);

            var secondStore = new DeviceKeyStore(secretStore, settings);
            DevicePublicIdentity second = await secondStore.GetPublicIdentityAsync(cancellationToken: TestContext.Current.CancellationToken);
            Assert.Equal(first.PublicKey, second.PublicKey);
            Assert.Equal(first.Fingerprint, second.Fingerprint);
            Assert.Equal("Test device", second.Nick);

            byte[] privateSeed = (await secretStore.GetAsync(DeviceKeyStore.SecretKey, cancellationToken: TestContext.Current.CancellationToken))!;
            try
            {
                string settingsText = File.ReadAllText(settings);
                string secretFile = File.ReadAllText(Path.Combine(root, "secrets", "consent", DeviceKeyStore.SecretKey + ".enc"));
                Assert.Contains("deviceNick", settingsText);
                Assert.DoesNotContain(Convert.ToBase64String(privateSeed), settingsText, StringComparison.Ordinal);
                Assert.DoesNotContain(Convert.ToHexStringLower(privateSeed), settingsText, StringComparison.OrdinalIgnoreCase);
                Assert.DoesNotContain(Convert.ToBase64String(privateSeed), secretFile, StringComparison.Ordinal);
                Assert.DoesNotContain(Convert.ToHexStringLower(privateSeed), secretFile, StringComparison.OrdinalIgnoreCase);
            }
            finally { CryptographicOperations.ZeroMemory(privateSeed); }
        }
        finally { if (Directory.Exists(root)) Directory.Delete(root, true); }
    }

    [Fact]
    public async Task Package_publish_uses_signed_create_and_version_routes()
    {
        var secretStore = new MemorySecretStore();
        await secretStore.SetAsync(DeviceKeyStore.SecretKey, new byte[32], cancellationToken: TestContext.Current.CancellationToken);
        var keys = new DeviceKeyStore(secretStore, Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"), "settings.json"));
        var signer = new DeviceKeySigner(keys, registerBeforeSigning: false);
        string fingerprint = (await keys.GetPublicIdentityAsync(cancellationToken: TestContext.Current.CancellationToken)).Fingerprint[..8];
        string endpoint = $"https://{Guid.NewGuid():N}.example.test/";
        var requests = new List<CapturedRequest>();
        CaptureHandler CreateHandler() => new((request, _) => Task.FromResult(JsonResponse(request.RequestUri!.AbsolutePath switch
        {
            "/devices" => $"{{\"deviceId\":\"device\",\"fingerprint\":\"{fingerprint}\",\"nick\":\"Phaket device\"}}",
            "/packages" => "{\"slug\":\"test-pack\",\"version\":1}",
            _ => "{\"slug\":\"test-pack\",\"version\":2}"
        })), requests);
        var identityServices = new DeviceIdentityServices(keys, signer, CreateHandler);
        string root = TestAccounts.TempPath();
        using var api = new ModpackApiClient(identityServices.CreateHttpClient(endpoint), root, signer);
        var pack = new ModpackDefinition
        {
            Name = "Test pack", GameId = "among-us",
            Items = [new ModpackMod { Name = "Mod A", Version = "1", Source = "github", Repository = "owner/repo", Tag = "v1", AssetId = "mod.zip" }]
        };

        await identityServices.RegisterDeviceAsync(endpoint, cancellationToken: TestContext.Current.CancellationToken);
        Assert.Equal(new ModpackPublishResult("test-pack", 1), await api.PublishAsync(pack, "test-pack", true, TestContext.Current.CancellationToken));
        Assert.Equal(new ModpackPublishResult("test-pack", 2), await api.PublishAsync(pack, "test-pack", false, TestContext.Current.CancellationToken));

        Assert.Equal(["/devices", "/packages", "/packages/test-pack/versions"], requests.Select(request => request.Path));
        Assert.All(requests, request => Assert.Equal("POST", request.Method));
        foreach (var request in requests)
        {
            string keyHeader = AssertHeader(request, "X-Device-Key");
            string timestampHeader = AssertHeader(request, "X-Timestamp");
            string nonce = AssertHeader(request, "X-Nonce");
            byte[] signature = Convert.FromBase64String(AssertHeader(request, "X-Signature"));
            byte[] publicKey = Convert.FromBase64String(keyHeader);
            Assert.Equal((await keys.GetPublicIdentityAsync(cancellationToken: TestContext.Current.CancellationToken)).PublicKey, publicKey);
            Assert.True(long.TryParse(timestampHeader, System.Globalization.NumberStyles.None,
                System.Globalization.CultureInfo.InvariantCulture, out long timestamp));
            Assert.True(DeviceKeySigner.TimestampIsWithinWindow(timestamp, DateTimeOffset.UtcNow.ToUnixTimeSeconds()));
            Assert.Matches("^[0-9a-f]{32}$", nonce);
            Assert.Equal(64, signature.Length);
            string canonical = DeviceKeySigner.CreateCanonicalRepresentation(request.Method, request.Path,
                timestampHeader, nonce, request.Body);
            Assert.True(DeviceKeySigner.VerifyForTest(publicKey, signature, canonical));
        }
    }

    [Fact]
    public async Task Modpack_publish_serializes_server_snapshot_and_signs_request()
    {
        string root = TestAccounts.TempPath();
        Directory.CreateDirectory(root);
        try
        {
            var secretStore = new MemorySecretStore();
            await secretStore.SetAsync(DeviceKeyStore.SecretKey, new byte[32], cancellationToken: TestContext.Current.CancellationToken);
            var keys = new DeviceKeyStore(secretStore, Path.Combine(root, "settings.json"));
            var signer = new DeviceKeySigner(keys);
            var capture = new CaptureHandler((_, _) => Task.FromResult(JsonResponse("{\"slug\":\"mod-pack\",\"version\":1}")));
            using var http = new HttpClient(new SignedHttpHandler(capture, keys, signer, new Uri("https://api.example.test/")))
            { BaseAddress = new Uri("https://api.example.test/") };
            using var api = new ModpackApiClient(http, root, signer);
            var pack = new ModpackDefinition
            {
                Name = "Mod pack", Description = "Snapshot", GameId = "among-us",
                Items = [new ModpackMod { Name = "Mod A", Version = "1.0", Source = "github", Repository = "owner/repo", Tag = "v1", AssetId = "mod.zip" }]
            };

            Assert.Equal(new ModpackPublishResult("mod-pack", 1), await api.PublishAsync(pack, "mod-pack", cancellationToken: TestContext.Current.CancellationToken));
            CapturedRequest published = Assert.Single(capture.Requests, request => request.Path == "/packages");
            Assert.Contains("X-Signature", published.Headers.Keys);
            using var body = JsonDocument.Parse(published.Body);
            Assert.Equal(1, body.RootElement.GetProperty("snapshot").GetProperty("schemaVersion").GetInt32());
            Assert.Equal("github", body.RootElement.GetProperty("snapshot").GetProperty("items")[0].GetProperty("source").GetString());
        }
        finally { if (Directory.Exists(root)) Directory.Delete(root, true); }
    }

    // Live run 2026-11-30: the pack editor stores the Thunderstore page as Link; such a pack must
    // publish (the snapshot drops Link for this source) instead of failing as "invalid".
    [Fact]
    public async Task Modpack_from_the_editor_with_a_thunderstore_link_publishes_without_the_link()
    {
        string root = TestAccounts.TempPath();
        Directory.CreateDirectory(root);
        try
        {
            var secretStore = new MemorySecretStore();
            await secretStore.SetAsync(DeviceKeyStore.SecretKey, new byte[32], cancellationToken: TestContext.Current.CancellationToken);
            var keys = new DeviceKeyStore(secretStore, Path.Combine(root, "settings.json"));
            var signer = new DeviceKeySigner(keys);
            var capture = new CaptureHandler((_, _) => Task.FromResult(JsonResponse("{\"slug\":\"qol\",\"version\":1}")));
            using var http = new HttpClient(new SignedHttpHandler(capture, keys, signer, new Uri("https://api.example.test/")))
            { BaseAddress = new Uri("https://api.example.test/") };
            using var api = new ModpackApiClient(http, root, signer);
            var pack = new ModpackDefinition
            {
                Name = "QoL", Description = "", GameId = "valheim",
                Items = [new ModpackMod { Name = "Advize-PlantEverything", Version = "1.21.4", Source = "thunderstore",
                    ModId = "65b2602f-d05a-47d6-8878-e7f94b8f96f3", Link = "https://thunderstore.io/c/valheim/p/Advize/PlantEverything/",
                    Dependencies = ["denikson-BepInExPack_Valheim-5.4.2351"] }]
            };

            Assert.Equal(new ModpackPublishResult("qol", 1), await api.PublishAsync(pack, "qol", cancellationToken: TestContext.Current.CancellationToken));
            using var body = JsonDocument.Parse(Assert.Single(capture.Requests, request => request.Path == "/packages").Body);
            var item = body.RootElement.GetProperty("snapshot").GetProperty("items")[0];
            Assert.Equal("65b2602f-d05a-47d6-8878-e7f94b8f96f3", item.GetProperty("modId").GetString());
            Assert.Equal(JsonValueKind.Null, item.GetProperty("link").ValueKind);
            // The server only accepts dependencies on items of the same pack; store strings stay local.
            Assert.Equal(0, item.GetProperty("dependencies").GetArrayLength());
        }
        finally { if (Directory.Exists(root)) Directory.Delete(root, true); }
    }

    // PAK-83: the production composition is App -> DeviceIdentityServices.Current -> SignedHttpHandler ->
    // DeviceKeyStore. A failed device registration must stop the publication before anything beyond the
    // refused registration reaches the network.
    [Fact]
    public async Task Modpack_publish_is_blocked_before_http_when_device_registration_fails()
    {
        string root = TestAccounts.TempPath();
        Directory.CreateDirectory(root);
        var secretStore = new MemorySecretStore();
        var keys = new DeviceKeyStore(secretStore, Path.Combine(root, "settings.json"));
        try
        {
            await secretStore.SetAsync(DeviceKeyStore.SecretKey, new byte[32], cancellationToken: TestContext.Current.CancellationToken);
            var requests = new List<CapturedRequest>();
            var handler = new CaptureHandler((_, _) => Task.FromResult(JsonResponse("{}")), requests);
            var identity = new DeviceIdentityServices(keys, new DeviceKeySigner(keys), () => handler);
            DeviceIdentityServices.SetCurrent(identity);
            const string endpoint = "https://api.example.test/";
            // The server answered without the device fingerprint: registration counts as failed.
            await Assert.ThrowsAsync<InvalidDataException>(() => identity.RegisterDeviceAsync(endpoint, TestContext.Current.CancellationToken));
            Assert.Equal(["/devices"], requests.Select(request => request.Path));

            // Same route the app takes when it has no signer of its own to hand.
            using var api = new ModpackApiClient(endpoint, root);
            var pack = new ModpackDefinition
            {
                Name = "Mod pack", Description = "Snapshot", GameId = "among-us",
                Items = [new ModpackMod { Name = "Mod A", Version = "1.0", Source = "github", Repository = "owner/repo", Tag = "v1", AssetId = "mod.zip" }]
            };
            await Assert.ThrowsAsync<InvalidDataException>(() => api.PublishAsync(pack, "mod-pack", cancellationToken: TestContext.Current.CancellationToken));
            // Only refused registrations left the device: the publication itself was never sent.
            Assert.DoesNotContain(requests, request => request.Path.StartsWith("/packages", StringComparison.Ordinal));
            Assert.All(requests, request => Assert.Equal("/devices", request.Path));
        }
        finally
        {
            // Fresh context: a Current left set here would register a deleted identity in later tests.
            DeviceIdentityServices.SetCurrent(new DeviceIdentityServices(keys, new DeviceKeySigner(keys, registerBeforeSigning: false)));
            if (Directory.Exists(root)) Directory.Delete(root, true);
        }
    }

    // PAK-83: a key store that cannot hand out the device key stops the request before the signer
    // would have sent it — no half-signed publication ever reaches the server.
    // PAK-155: the server's refusal code reaches the user, and a Nexus item's local archive path
    // never leaves the device.
    [Fact]
    public async Task A_refused_publication_keeps_the_server_code_and_sends_no_local_path()
    {
        string root = TestAccounts.TempPath();
        Directory.CreateDirectory(root);
        try
        {
            var secretStore = new MemorySecretStore();
            await secretStore.SetAsync(DeviceKeyStore.SecretKey, new byte[32], cancellationToken: TestContext.Current.CancellationToken);
            var keys = new DeviceKeyStore(secretStore, Path.Combine(root, "settings.json"));
            var signer = new DeviceKeySigner(keys, registerBeforeSigning: false);
            var capture = new CaptureHandler((_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.Conflict)
            {
                Content = new StringContent("""{"error":{"code":"PACKAGE_SLUG_TAKEN","message":"taken"}}""", Encoding.UTF8, "application/json")
            }));
            using var api = new ModpackApiClient(new HttpClient(capture) { BaseAddress = new Uri("https://api.example.test/") }, root, signer);
            var pack = new ModpackDefinition
            {
                Name = "Pack", GameId = "valheim",
                Items = [new ModpackMod { Name = "Nexus mod", Version = "1", Source = "nexus",
                    Link = "https://www.nexusmods.com/valheim/mods/1", ManualPath = "/home/someone/Downloads/mod.zip" }]
            };
            var refused = await Assert.ThrowsAsync<ModpackPublishException>(() => api.PublishAsync(pack, "pack", true, TestContext.Current.CancellationToken));
            Assert.Equal(("PACKAGE_SLUG_TAKEN", 409), (refused.Code, refused.Status));
            Assert.Equal("Catalog.PublishError.PACKAGE_SLUG_TAKEN", ModpackPublishException.MessageKey(refused));
            var sent = Encoding.UTF8.GetString(Assert.Single(capture.Requests).Body);
            Assert.DoesNotContain("manualPath", sent, StringComparison.Ordinal);
            Assert.DoesNotContain("/home/someone", sent, StringComparison.Ordinal);
        }
        finally { if (Directory.Exists(root)) Directory.Delete(root, true); }
    }

    // PAK-155: every field the client sends is one the server's strict records know (fixture mirrors them).
    [Fact]
    public async Task Every_published_field_is_part_of_the_server_contract()
    {
        string root = TestAccounts.TempPath();
        Directory.CreateDirectory(root);
        try
        {
            using var contract = JsonDocument.Parse(File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "fixtures", "package-snapshot-contract.json")));
            HashSet<string> Allowed(string name) => contract.RootElement.GetProperty(name).EnumerateArray().Select(e => e.GetString()!).ToHashSet();
            var secretStore = new MemorySecretStore();
            await secretStore.SetAsync(DeviceKeyStore.SecretKey, new byte[32], cancellationToken: TestContext.Current.CancellationToken);
            var keys = new DeviceKeyStore(secretStore, Path.Combine(root, "settings.json"));
            var capture = new CaptureHandler((_, _) => Task.FromResult(JsonResponse("""{"slug":"all","version":1}""")));
            using var api = new ModpackApiClient(new HttpClient(capture) { BaseAddress = new Uri("https://api.example.test/") }, root,
                new DeviceKeySigner(keys, registerBeforeSigning: false));
            var pack = new ModpackDefinition
            {
                Name = "All sources", GameId = "among-us",
                Items =
                [
                    new ModpackMod { Name = "T", Version = "1", Source = "thunderstore", ModId = "11111111-1111-4111-8111-111111111111" },
                    new ModpackMod { Name = "S", Version = "1", Source = "susmodder", ModId = "13" },
                    new ModpackMod { Name = "G", Version = "v1", Source = "github", Repository = "o/r", Tag = "v1", AssetId = "1",
                        Sha256 = new string('a', 64), Dependencies = ["T"] },
                    new ModpackMod { Name = "N", Version = "1", Source = "nexus", Link = "https://www.nexusmods.com/amongus/mods/1", ManualPath = "/x/m.zip" },
                ]
            };
            await api.PublishAsync(pack, "all", true, TestContext.Current.CancellationToken);
            using var body = JsonDocument.Parse(Assert.Single(capture.Requests).Body);
            var snapshot = body.RootElement.GetProperty("snapshot");
            Assert.Subset(Allowed("snapshot"), snapshot.EnumerateObject().Select(p => p.Name).ToHashSet());
            foreach (var item in snapshot.GetProperty("items").EnumerateArray())
                Assert.Subset(Allowed("item"), item.EnumerateObject().Select(p => p.Name).ToHashSet());
        }
        finally { if (Directory.Exists(root)) Directory.Delete(root, true); }
    }

    // PAK-154: a pinned pack goes out as schema 2 with its build; a server from before the pin (it
    // refuses unknown fields) gets the same pack as schema 1, and an unpinned pack never names "game".
    [Fact]
    public async Task A_pinned_pack_publishes_its_build_and_falls_back_on_an_older_server()
    {
        string root = TestAccounts.TempPath();
        Directory.CreateDirectory(root);
        try
        {
            var secretStore = new MemorySecretStore();
            await secretStore.SetAsync(DeviceKeyStore.SecretKey, new byte[32], cancellationToken: TestContext.Current.CancellationToken);
            var keys = new DeviceKeyStore(secretStore, Path.Combine(root, "settings.json"));
            int calls = 0;
            var capture = new CaptureHandler((_, _) => Task.FromResult(++calls == 1
                ? new HttpResponseMessage(HttpStatusCode.BadRequest) { Content = new StringContent("""{"error":{"code":"INVALID_PACKAGE"}}""", Encoding.UTF8, "application/json") }
                : JsonResponse("""{"slug":"pinned","version":1}""")));
            using var api = new ModpackApiClient(new HttpClient(capture) { BaseAddress = new Uri("https://api.example.test/") }, root,
                new DeviceKeySigner(keys, registerBeforeSigning: false));
            var pack = new ModpackDefinition
            {
                Name = "Pinned", GameId = "valheim", Game = new ModpackGamePin("steam", "26948984", [new ModpackDepotPin("892971", "853228340114251592")]),
                Items = [new ModpackMod { Name = "T", Version = "1", Source = "thunderstore", ModId = "11111111-1111-4111-8111-111111111111" }]
            };

            Assert.Equal(new ModpackPublishResult("pinned", 1), await api.PublishAsync(pack, "pinned", true, TestContext.Current.CancellationToken));

            using var first = JsonDocument.Parse(capture.Requests[0].Body);
            var v2 = first.RootElement.GetProperty("snapshot");
            Assert.Equal(2, v2.GetProperty("schemaVersion").GetInt32());
            Assert.Equal("26948984", v2.GetProperty("game").GetProperty("buildId").GetString());
            Assert.Equal("853228340114251592", v2.GetProperty("game").GetProperty("depots")[0].GetProperty("manifestId").GetString());
            using var retry = JsonDocument.Parse(capture.Requests[1].Body);
            var v1 = retry.RootElement.GetProperty("snapshot");
            Assert.Equal(1, v1.GetProperty("schemaVersion").GetInt32());
            Assert.False(v1.TryGetProperty("game", out _));
        }
        finally { if (Directory.Exists(root)) Directory.Delete(root, true); }
    }

    // PAK-160: withdrawal is a signed POST /packages/{slug}/withdraw with an empty body; a pack the
    // device does not own answers NOT_FOUND, kept as the code.
    [Fact]
    public async Task Withdrawal_is_a_signed_empty_post_and_keeps_the_refusal_code()
    {
        string root = TestAccounts.TempPath();
        Directory.CreateDirectory(root);
        try
        {
            var secretStore = new MemorySecretStore();
            await secretStore.SetAsync(DeviceKeyStore.SecretKey, new byte[32], cancellationToken: TestContext.Current.CancellationToken);
            var keys = new DeviceKeyStore(secretStore, Path.Combine(root, "settings.json"));
            int calls = 0;
            var capture = new CaptureHandler((_, _) => Task.FromResult(++calls == 1
                ? JsonResponse("""{"slug":"mine","withdrawn":true}""")
                : new HttpResponseMessage(HttpStatusCode.NotFound) { Content = new StringContent("""{"error":{"code":"NOT_FOUND"}}""", Encoding.UTF8, "application/json") }));
            using var api = new ModpackApiClient(new HttpClient(capture) { BaseAddress = new Uri("https://api.example.test/") }, root,
                new DeviceKeySigner(keys, registerBeforeSigning: false));
            await api.WithdrawAsync("mine", TestContext.Current.CancellationToken);
            var sent = Assert.Single(capture.Requests);
            Assert.Equal(("POST", "/packages/mine/withdraw", 0), (sent.Method, sent.Path, sent.Body.Length));
            Assert.Contains("X-Signature", sent.Headers.Keys);
            var refused = await Assert.ThrowsAsync<ModpackPublishException>(() => api.WithdrawAsync("theirs", TestContext.Current.CancellationToken));
            Assert.Equal("NOT_FOUND", refused.Code);
        }
        finally { if (Directory.Exists(root)) Directory.Delete(root, true); }
    }

    // PAK-154 Epic: the pin goes out with its manifest hashes; a server without that field gets the
    // pin alone, and one without pins at all gets schema 1.
    [Fact]
    public async Task An_epic_pin_falls_back_from_hashes_to_the_pin_to_schema_one()
    {
        string root = TestAccounts.TempPath();
        Directory.CreateDirectory(root);
        try
        {
            var secretStore = new MemorySecretStore();
            await secretStore.SetAsync(DeviceKeyStore.SecretKey, new byte[32], cancellationToken: TestContext.Current.CancellationToken);
            var keys = new DeviceKeyStore(secretStore, Path.Combine(root, "settings.json"));
            int calls = 0;
            var capture = new CaptureHandler((_, _) => Task.FromResult(++calls < 3
                ? new HttpResponseMessage(HttpStatusCode.BadRequest) { Content = new StringContent("""{"error":{"code":"INVALID_PACKAGE"}}""", Encoding.UTF8, "application/json") }
                : JsonResponse("""{"slug":"e","version":1}""")));
            using var api = new ModpackApiClient(new HttpClient(capture) { BaseAddress = new Uri("https://api.example.test/") }, root,
                new DeviceKeySigner(keys, registerBeforeSigning: false));
            var pack = new ModpackDefinition
            {
                Name = "E", GameId = "among-us",
                Game = new ModpackGamePin("epic", "", [], ["963137e4c29d4c79a81323b8fab03a40_2024.11.26.manifest"], [new string('b', 64)]),
                Items = [new ModpackMod { Name = "T", Version = "1", Source = "thunderstore", ModId = "11111111-1111-4111-8111-111111111111" }]
            };
            await api.PublishAsync(pack, "e", true, TestContext.Current.CancellationToken);
            JsonElement Snapshot(int i) => JsonDocument.Parse(capture.Requests[i].Body).RootElement.GetProperty("snapshot");
            Assert.True(Snapshot(0).GetProperty("game").TryGetProperty("manifestSha256", out _));
            Assert.Equal("epic", Snapshot(1).GetProperty("game").GetProperty("store").GetString());
            Assert.False(Snapshot(1).GetProperty("game").TryGetProperty("manifestSha256", out _));
            Assert.False(Snapshot(2).TryGetProperty("game", out _));
        }
        finally { if (Directory.Exists(root)) Directory.Delete(root, true); }
    }

    [Fact]
    public async Task Unavailable_key_store_stops_signed_publish_before_any_http()
    {
        string root = TestAccounts.TempPath();
        Directory.CreateDirectory(root);
        try
        {
            var keys = new DeviceKeyStore(new UnavailableSecretStore(), Path.Combine(root, "settings.json"));
            var requests = new List<CapturedRequest>();
            using var api = new ModpackApiClient(
                new HttpClient(new SignedHttpHandler(new CaptureHandler((_, _) => Task.FromResult(JsonResponse("{}")), requests),
                    keys, new DeviceKeySigner(keys), new Uri("https://api.example.test/")))
                { BaseAddress = new Uri("https://api.example.test/") },
                root, new DeviceKeySigner(keys));
            var pack = new ModpackDefinition
            {
                Name = "Mod pack", Description = "Snapshot", GameId = "among-us",
                Items = [new ModpackMod { Name = "Mod A", Version = "1.0", Source = "github", Repository = "owner/repo", Tag = "v1", AssetId = "mod.zip" }]
            };
            await Assert.ThrowsAsync<SecretStoreException>(() => api.PublishAsync(pack, "mod-pack", cancellationToken: TestContext.Current.CancellationToken));
            Assert.Empty(requests);
        }
        finally { if (Directory.Exists(root)) Directory.Delete(root, true); }
    }

    [AvaloniaFact]
    public async Task Accounts_identity_card_renders_headless()
    {
        string root = TestAccounts.TempPath();
        Directory.CreateDirectory(root);
        try
        {
            var accounts = new AccountServices(new MemorySecretStore(), root);
            var viewModel = new AccountsViewModel(accounts);
            await viewModel.DeviceIdentity.Initialization;
            var window = new Window { Width = 1280, Height = 800, Content = new AccountsView { DataContext = viewModel } };
            window.Show();
            Dispatcher.UIThread.RunJobs();
            Directory.CreateDirectory(RenderArtifacts.Directory);
            using var frame = window.CaptureRenderedFrame();
            Assert.NotNull(frame);
            frame.Save(RenderArtifacts.Path("32-identity.png"), PngBitmapEncoderOptions.Default);
            window.Close();
        }
        finally { if (Directory.Exists(root)) Directory.Delete(root, true); }
    }

    private static string AssertHeader(CapturedRequest request, string name)
    {
        Assert.True(request.Headers.TryGetValue(name, out string? value), $"Missing {name} on {request.Method} {request.Path}.");
        Assert.False(string.IsNullOrWhiteSpace(value));
        return value!;
    }

    private static HttpResponseMessage JsonResponse(string json) => new(HttpStatusCode.OK)
    {
        Content = new StringContent(json, Encoding.UTF8, "application/json")
    };
}
