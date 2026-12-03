using System.IO.Compression;
using System.Security.Cryptography;
using System.Text.Json;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Media.Imaging;
using Avalonia.Threading;
using Phaket.Core.Catalog;
using Phaket.Core.Domain;
using Phaket.Core.Execution;
using Phaket.Core.Mods;
using Phaket.Core.Omrl;
using Phaket.Core.Platforms;
using Phaket.Services;
using Phaket.ViewModels;
using Phaket.Views;

namespace Phaket.Tests;

// PAK-146 review 8: an empty vanilla cache must not end in a dead end and must not fetch anything
// before the user agrees. The plan names the exact build (version+manifest from the installation's
// own appmanifest) and the mods; accepting it is the consent that fetches that build once, verifies
// it (marker + tree hash) and only then plans and installs. Fixtures only: temp app data, a temp
// Steam library, a fake provisioner. No Steam, no real game, no network.
public sealed class Pak146BaseFetchConsentTests : IDisposable
{
    private const string BuildId = "24302054";
    private const string Manifest = "1298083356997541927";
    private const string Version = "2026.8.18";
    private const string GameId = "among-us";
    private const string Entry = "BepInEx/plugins/Base Mod/mod.dll";

    private readonly string root = Directory.CreateTempSubdirectory("phaket-pak146c-").FullName;
    private string AppData => Path.Combine(root, "appdata");
    private string VanillaRoot => Path.Combine(root, "steamapps", "common", "Among Us");
    private string CacheRoot => Path.Combine(AppData, "vanilla-cache");

    public Pak146BaseFetchConsentTests()
    {
        GitHubReleaseService.ClearCache();
        Directory.CreateDirectory(AppData);
        Directory.CreateDirectory(Path.Combine(VanillaRoot, "Among Us_Data"));
        File.WriteAllText(Path.Combine(VanillaRoot, "Among Us_Data", "sharedassets0.assets"), "vanilla assets");
        File.WriteAllText(Path.Combine(VanillaRoot, "Among Us_Data", "level0"), "level");
        File.WriteAllBytes(Path.Combine(VanillaRoot, "Among Us.exe"), PeHeader());

        File.WriteAllText(Path.Combine(root, "steamapps", "appmanifest_945360.acf"), $$"""
            "AppState"
            {
                "appid"		"945360"
                "name"		"Among Us"
                "buildid"		"{{BuildId}}"
                "branch"		"public"
                "manifest"		"1"
                "installdir"	"Among Us"
                "InstalledDepots"
                {
                    "945361"
                    {
                        "manifest"		"{{Manifest}}"
                    }
                }
            }
            """);
        WriteBuild();
    }

    // A game with content, language and DLC depots: the game's own files are in the registered
    // content depot, so its pair is still one documented pin.
    private void WriteAppManifest(params (string Depot, string Manifest)[] depots) =>
        File.WriteAllText(Path.Combine(root, "steamapps", "appmanifest_945360.acf"), $$"""
            "AppState"
            {
                "appid"		"945360"
                "name"		"Among Us"
                "buildid"		"{{BuildId}}"
                "branch"		"public"
                "manifest"		"1"
                "installdir"	"Among Us"
                "InstalledDepots"
                {
            {{string.Join(Environment.NewLine, depots.Select(depot =>
                $"        \"{depot.Depot}\"{Environment.NewLine}        {{{Environment.NewLine}"
                + (depot.Manifest.Length == 0 ? "" : $"            \"manifest\"\t\t\"{depot.Manifest}\"{Environment.NewLine}")
                + "        }"))}}
                }
            }
            """);

    // The registry row for this build, with its own (wrong) depot list when one is given.
    private void WriteBuild(string manifest = Manifest, string depot = "945361", string buildId = BuildId,
        string version = Version) =>
        WriteBuilds((manifest, depot, buildId, version));

    private void WriteBuilds(params (string Manifest, string Depot, string BuildId, string Version)[] builds)
    {
        using var db = new CatalogStore(Path.Combine(AppData, "catalog.db"));
        db.ReplaceAll(JsonSerializer.SerializeToElement(builds.Select((build, index) => new
        {
            id = $"build-fixture-{index}", gameId = GameId, store = "steam", versionLabel = build.Version,
            buildId = build.BuildId, depotIds = new[] { build.Depot }, manifestIds = new[] { build.Manifest },
            branch = "public", availabilityStatus = "verified", source = "fixture", sourceReference = "fixture",
            confidence = 1.0, provenance = "fixture",
        })), 1, null);
    }

    private static byte[] PeHeader()
    {
        var bytes = new byte[512];
        void U16(int o, ushort v) => System.Buffers.Binary.BinaryPrimitives.WriteUInt16LittleEndian(bytes.AsSpan(o), v);
        void U32(int o, uint v) => System.Buffers.Binary.BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(o), v);
        U16(0, 0x5a4d); U32(0x3c, 0x80); U32(0x80, 0x4550); U16(0x84, 0x14c); U16(0x94, 224); U16(0x98, 0x10b); U32(0x98 + 92, 16);
        return bytes;
    }

    public void Dispose()
    {
        if (!Directory.Exists(root)) return;
        try { Directory.Delete(root, recursive: true); }
        catch (IOException ex) { throw new IOException($"temp tree could not be removed: {root}", ex); }
    }

    private static byte[] Zip(string entry, string text)
    {
        using var buffer = new MemoryStream();
        using (var archive = new ZipArchive(buffer, ZipArchiveMode.Create, leaveOpen: true))
        using (var writer = new StreamWriter(archive.CreateEntry(entry).Open())) writer.Write(text);
        return buffer.ToArray();
    }

    private sealed class Transport(byte[] archive) : IPackageTransport
    {
        public Task<Stream> OpenReadAsync(string source, CancellationToken cancellationToken) =>
            Task.FromResult<Stream>(new MemoryStream(archive, writable: false));
    }

    // Writes the installation's own vanilla content: that is what DepotDownloader would produce
    // for this pinned build, so the installation stays the verified copy of the fetched tree.
    private sealed class Provisioner : IBaseGameSource
    {
        public int Calls { get; private set; }
        public string? LastVersion { get; private set; }
        public string? LastManifest { get; private set; }
        public string? LastDepot { get; private set; }
        public bool Fail { get; set; }
        // Depots run by hand: block the fetch until the test releases it.
        public TaskCompletionSource? Gate { get; set; }
        // An independent depot downloader that ignores the token: its result arrives late.
        public bool IgnoresCancellation { get; set; }
        public bool MissingFile { get; set; }
        public bool Cancels { get; set; }

        public async Task<BaseGamePrepareResult> TryPrepareAsync(string store, string version, string? manifestId,
            string targetDirectory, CancellationToken ct = default, string? depotId = null)
        {
            Calls++;
            LastVersion = version;
            LastManifest = manifestId;
            LastDepot = depotId;
            if (Gate is not null) await Gate.Task.WaitAsync(IgnoresCancellation ? CancellationToken.None : ct);
            if (!IgnoresCancellation) ct.ThrowIfCancellationRequested();
            if (Cancels) throw new OperationCanceledException(ct);
            if (Fail) return BaseGamePrepareResult.Fail(ErrorCodes.ArtifactDownloadUnavailable);
            // The tool fetches independently of the installation (another tree, same content), so
            // the promotion is checked against a source the fetch itself did not produce.
            Directory.CreateDirectory(Path.Combine(targetDirectory, "Among Us_Data"));
            File.WriteAllText(Path.Combine(targetDirectory, "Among Us_Data", "sharedassets0.assets"), "vanilla assets");
            File.WriteAllBytes(Path.Combine(targetDirectory, "Among Us.exe"), PeHeader());
            if (!MissingFile) File.WriteAllText(Path.Combine(targetDirectory, "Among Us_Data", "level0"), "level");
            return BaseGamePrepareResult.Ok;
        }
    }

    private GameCatalogItem Game()
    {
        var game = new GameCatalogItem(GameDefinitions.LoadAll().Single(item => item.Slug == GameId), "", "");
        game.Installations.Add(new SteamInstallation(new Installation("test", "steam-edition", VanillaRoot),
            new SteamAppManifest("945360", "Among Us", BuildId, "public", "1", "Among Us", 1),
            new SteamLibrary(root, false), GameAvailability.Installed));
        return game;
    }

    private const string Repository = "example/pak146-consent";

    private static ModpackDefinition Pack() => new()
    {
        Id = "consent-pack", Name = "Consent pack", Author = "Test", Version = "1", GameId = GameId,
        Items =
        [
            new ModpackMod
            {
                Name = "Base Mod", Version = "1", Source = "github", Repository = Repository,
                Tag = "v1.0.0", AssetId = "42", Link = $"https://github.com/{Repository}/releases/download/v1.0.0/mod.zip",
            }
        ]
    };

    private sealed class GitHubHandler(byte[] archive) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(new HttpResponseMessage(System.Net.HttpStatusCode.OK)
            {
                Content = new ByteArrayContent(JsonSerializer.SerializeToUtf8Bytes(new[]
                {
                    new
                    {
                        id = 7, tag_name = "v1.0.0", name = "Release", published_at = "2026-01-01T00:00:00Z",
                        prerelease = false, draft = false,
                        assets = new[]
                        {
                            new
                            {
                                id = 42, name = "mod.zip", size = archive.Length,
                                browser_download_url = $"https://github.com/{Repository}/releases/download/v1.0.0/mod.zip"
                            }
                        }
                    }
                }))
            });
    }

    private ModpackInstallService Service(Provisioner provisioner, int? prompts = null)
    {
        var archive = Zip(Entry, "mod fixture");
        var service = new ModpackInstallService(AppData,
            packageTransport: new Transport(archive),
            githubService: new GitHubReleaseService(new HttpClient(new GitHubHandler(archive))),
            steamPrompt: (_, _) => { if (prompts is not null) prompts++; return Task.FromResult("123456"); });
        service.BaseGameSourceOverride = provisioner;
        return service;
    }

    // The preview a missing cache produces, as the page receives it from the service.
    // shortcut: this consent is refused by the disabled download; a stop is only reachable once it is
    // re-enabled, in that change's own tests.
    private static ModpackInstallPlan ModpackInstallPlanPreview() =>
        new("test", ["Catalog.PlanBaseFetch"], [], BaseFetchRequired: true, BaseStore: "steam",
            BaseVersion: Version, BaseManifestId: Manifest, BaseDepotId: "945361");

    // A stop the page would send while its first consent is working: the run's own token reaches the
    // service, which refuses before the provider, the lock and any write.
    [Fact]
    public async Task A_preview_stopped_by_the_caller_never_fetches_or_writes()
    {
        var provisioner = new Provisioner();
        var service = Service(provisioner);
        var preview = ModpackInstallPlanPreview();
        using var cancelled = new CancellationTokenSource();
        await cancelled.CancelAsync();

        // The consent the page withdraws: the run's own token, cancelled while the gate was open.
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            service.InstallAsync(Game(), Pack(), preview, cancellationToken: cancelled.Token));

        Assert.Equal(0, provisioner.Calls);
        Assert.False(Directory.Exists(CacheEntry));
        Assert.False(Directory.Exists(Path.Combine(CacheRoot, GameId, "steam")));
        Assert.Empty(InstallRegistryOf());
        Assert.True(OnlySeededProfiles());
    }

    private static string Snapshot(string directory) => string.Join("\n",
        Directory.GetFiles(directory, "*", SearchOption.AllDirectories)
            .OrderBy(path => path, StringComparer.Ordinal)
            .Select(path => Path.GetRelativePath(directory, path) + "=" + Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(path)))));

    private string CacheEntry => VanillaCache.DirectoryFor(CacheRoot, GameId, "steam", Version);

    // The profile store seeds sample profiles for a fresh app data; the assertions here are about
    // the install, so the comparison is against the state read before the first run.
    private ProfileStore ProfileStore()
    {
        Directory.CreateDirectory(Path.Combine(AppData, "modpack-profiles"));
        return new ProfileStore(AppData);
    }

    // The seeded samples only: an install adds a profile of its own, so any other name is a
    // profile this run (or an earlier test in this fixture) created.
    private bool OnlySeededProfiles() =>
        ProfileStore().For(GameId).Profiles.All(profile => profile.Name != "Consent pack");

    [Fact]
    public async Task Missing_cache_preview_names_the_exact_build_and_fetches_nothing()
    {
        var provisioner = new Provisioner();
        var vanillaBefore = Snapshot(VanillaRoot);

        var plan = await Service(provisioner).PrepareAsync(Game(), Pack(), TestContext.Current.CancellationToken);

        
        // Not runnable yet, but readable: the exact build and the mods are named.
        Assert.False(plan.CanInstall);
        Assert.True(plan.BaseFetchRequired);
        Assert.Equal("steam", plan.BaseStore);
        Assert.Equal(Version, plan.BaseVersion);
        // The pin is the pair from the appmanifest: that depot and its installed manifest.
        // A build id is never used as a manifest id.
        Assert.Equal("945361", plan.BaseDepotId);
        Assert.Equal(Manifest, plan.BaseManifestId);
        Assert.NotEqual(BuildId, plan.BaseManifestId);
        Assert.Null(plan.BaseFetchBlockReason);
        Assert.True(plan.CanFetch);
        Assert.Contains(plan.Steps, step => step.StartsWith("Catalog.PlanBaseFetch", StringComparison.Ordinal)
            && step.Contains("2026.8.18", StringComparison.Ordinal) && step.Contains(Manifest, StringComparison.Ordinal));
        Assert.Contains(plan.Steps, step => step.StartsWith("Catalog.PlanModSource", StringComparison.Ordinal) && step.Contains("Base Mod", StringComparison.Ordinal));
        Assert.DoesNotContain(plan.Steps, step => step.Contains("file.copy", StringComparison.Ordinal));
        // Nothing was fetched, written or registered.
        Assert.Equal(0, provisioner.Calls);
        Assert.False(Directory.Exists(CacheEntry));
        Assert.Equal(vanillaBefore, Snapshot(VanillaRoot));
        Assert.Empty(new InstallRegistry(Path.Combine(AppData, "installs.json")).ForGame(GameId));
    }

    [Fact]
    public async Task Refusing_the_preview_never_provisions_and_keeps_everything()
    {
        var provisioner = new Provisioner();
        var prompts = 0;
        var service = Service(provisioner, prompts);
        var vanillaBefore = Snapshot(VanillaRoot);
        var preview = await service.PrepareAsync(Game(), Pack(), TestContext.Current.CancellationToken);
        Assert.True(preview.BaseFetchRequired);

        // The user only closes the dialog: no InstallAsync call, so no fetch, no prompt, no write.
        Assert.Equal(0, provisioner.Calls);
        Assert.Equal(0, prompts);
        Assert.False(Directory.Exists(CacheEntry));
        Assert.Equal(vanillaBefore, Snapshot(VanillaRoot));
    }

    // Accepting the preview fetches the ONE pinned build into the shared cache (never the game
    // folder) and answers with the full plan: that plan is the next, separate consent.
    [Fact]
    public async Task Accepting_the_preview_fetches_the_pinned_build_and_answers_with_the_full_plan()
    {
        var provisioner = new Provisioner();
        var service = Service(provisioner);
        var vanillaBefore = Snapshot(VanillaRoot);
        var preview = await service.PrepareAsync(Game(), Pack(), TestContext.Current.CancellationToken);
        Assert.True(preview.BaseFetchRequired);

        var fetched = await service.InstallAsync(Game(), Pack(), preview, cancellationToken: TestContext.Current.CancellationToken);

        Assert.True(fetched.Success, fetched.Error);
        Assert.Equal(ModpackInstallStage.Fetched, fetched.Stage);
        Assert.True(fetched.Plan is { CanInstall: true, BaseFetchRequired: false }, fetched.Plan?.BlockReason);
        Assert.Equal(1, provisioner.Calls);
        Assert.NotNull(VanillaTree.Verify(CacheEntry, "steam", Version, Manifest));
        Assert.Equal(vanillaBefore, Snapshot(VanillaRoot)); // the game folder is never written
        Assert.False(Directory.Exists(Path.Combine(AppData, "state", "packages", GameId)) &&
            Directory.EnumerateFileSystemEntries(Path.Combine(AppData, "state", "packages", GameId)).Any(),
            "the fetch builds no package tree; only the full plan's consent does");
        Assert.Empty(new InstallRegistry(Path.Combine(AppData, "installs.json")).ForGame(GameId));
    }

    // The provider is asked for exactly the build the preview named.
    [Fact]
    public async Task The_provider_is_asked_for_the_pinned_build_only()
    {
        var provisioner = new Provisioner();
        var service = Service(provisioner);
        var preview = await service.PrepareAsync(Game(), Pack(), TestContext.Current.CancellationToken);

        var fetched = await service.InstallAsync(Game(), Pack(), preview, cancellationToken: TestContext.Current.CancellationToken);

        Assert.True(fetched.Success, fetched.Error);
        Assert.Equal(1, provisioner.Calls);
        Assert.Equal(Version, provisioner.LastVersion);
        Assert.Equal(Manifest, provisioner.LastManifest);
        Assert.Equal(preview.BaseDepotId, provisioner.LastDepot);
    }

    // PAK-146 fail-closed: a preview the host filled in by hand names no execution context, so
    // the install refuses it as unverified. The plan is never accepted and nothing runs.
    [Fact]
    public async Task A_public_plan_without_an_execution_context_is_refused()
    {
        var preview = await Service(new Provisioner()).PrepareAsync(Game(), Pack(), TestContext.Current.CancellationToken);

        var result = await Service(new Provisioner()).InstallAsync(Game(), Pack(),
            preview with { BaseFetchRequired = false }, cancellationToken: TestContext.Current.CancellationToken);

        Assert.False(result.Success);
        Assert.Equal("Catalog.InstallPlanFailed", result.Error);
        Assert.False(Directory.Exists(CacheEntry));
    }

    // A verified cache needs no fetch: the run builds the package tree beside the game from it.
    [Fact]
    public async Task A_verified_cache_needs_no_fetch_and_the_run_builds_the_package_beside_the_game()
    {
        ProvisionVerifiedCache();
        var cacheBefore = Snapshot(CacheEntry);
        var vanillaBefore = Snapshot(VanillaRoot);
        var provisioner = new Provisioner();
        var service = Service(provisioner);
        var game = Game();

        var plan = await service.PrepareAsync(game, Pack(), TestContext.Current.CancellationToken);
        Assert.False(plan.BaseFetchRequired);
        Assert.True(plan.CanInstall, plan.BlockReason);
        var result = await service.InstallAsync(game, Pack(), plan, cancellationToken: TestContext.Current.CancellationToken);

        Assert.True(result.Success, result.Error);
        Assert.Equal(0, provisioner.Calls);
        Assert.Equal(cacheBefore, Snapshot(CacheEntry));
        Assert.Equal(vanillaBefore, Snapshot(VanillaRoot));
        Assert.True(File.Exists(Path.Combine(AppData, "state", "packages", GameId, plan.PackageId!, "Among Us.exe")));
        Assert.NotEmpty(new InstallRegistry(Path.Combine(AppData, "installs.json")).ForGame(GameId));
    }

    // Writes a verified cache entry from the installation's own files, marker last: exactly what a
    // successful (but currently disabled) fetch would have promoted.
    private void ProvisionVerifiedCache()
    {
        Directory.CreateDirectory(Path.Combine(CacheEntry, "Among Us_Data"));
        File.Copy(Path.Combine(VanillaRoot, "Among Us.exe"), Path.Combine(CacheEntry, "Among Us.exe"), overwrite: true);
        File.Copy(Path.Combine(VanillaRoot, "Among Us_Data", "sharedassets0.assets"),
            Path.Combine(CacheEntry, "Among Us_Data", "sharedassets0.assets"), overwrite: true);
        File.Copy(Path.Combine(VanillaRoot, "Among Us_Data", "level0"),
            Path.Combine(CacheEntry, "Among Us_Data", "level0"), overwrite: true);
        VanillaCache.WriteMarker(CacheEntry, new VanillaCacheMarker("steam", Version, Manifest, "fixture", DateTimeOffset.UtcNow));
    }

    // PAK-146 fail-closed: an entry that is a symlink (or resolves outside the cache root) is not
    // trusted as the base. The plan is a refusal (not a preview that pretends a fetch would help
    // silently), the foreign tree is never read for a package and nothing in it is deleted.
    [Fact]
    public async Task A_symlinked_cache_entry_is_refused_and_its_foreign_tree_is_left_alone()
    {
        // A verified-looking tree outside the cache root, and a symlink at the entry path to it.
        var foreign = Path.Combine(root, "foreign-vanilla");
        Directory.CreateDirectory(Path.Combine(foreign, "Among Us_Data"));
        File.Copy(Path.Combine(VanillaRoot, "Among Us.exe"), Path.Combine(foreign, "Among Us.exe"), overwrite: true);
        File.Copy(Path.Combine(VanillaRoot, "Among Us_Data", "sharedassets0.assets"),
            Path.Combine(foreign, "Among Us_Data", "sharedassets0.assets"), overwrite: true);
        File.Copy(Path.Combine(VanillaRoot, "Among Us_Data", "level0"),
            Path.Combine(foreign, "Among Us_Data", "level0"), overwrite: true);
        VanillaCache.WriteMarker(foreign, new VanillaCacheMarker("steam", Version, Manifest, "fixture", DateTimeOffset.UtcNow));
        Directory.CreateDirectory(Path.GetDirectoryName(CacheEntry)!);
        // Some platforms cannot create symlinks without privilege: the assertion below only fires
        // when the link exists, so the test is skipped (not silently green) when it cannot.
        try { Directory.CreateSymbolicLink(CacheEntry, foreign); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or PlatformNotSupportedException)
        {
            Assert.Skip($"Directory links unavailable ({ex.GetType().Name}): {ex.Message}");
            return;
        }

        var foreignBefore = Snapshot(foreign);
        var service = Service(new Provisioner());

        var plan = await service.PrepareAsync(Game(), Pack(), TestContext.Current.CancellationToken);

        // Not a verified base: the plan falls back to the preview, never a package on a link.
        Assert.False(plan.CanInstall);
        Assert.Null(plan.VanillaCacheDirectory);
        Assert.True(plan.BaseFetchRequired);
        // Accepting it refuses (provisioning disabled) and writes nothing to the foreign tree.
        var result = await service.InstallAsync(Game(), Pack(), plan, cancellationToken: TestContext.Current.CancellationToken);
        Assert.False(result.Success);
        Assert.Equal(foreignBefore, Snapshot(foreign));
        Assert.True(new DirectoryInfo(CacheEntry).LinkTarget is not null, "the fixture link must remain");
    }

    [Fact]
    public async Task A_failing_provider_publishes_nothing_and_leaves_no_staging()
    {
        var provisioner = new Provisioner { Fail = true };
        var service = Service(provisioner);
        var vanillaBefore = Snapshot(VanillaRoot);
        var preview = await service.PrepareAsync(Game(), Pack(), TestContext.Current.CancellationToken);

        var result = await service.InstallAsync(Game(), Pack(), preview, cancellationToken: TestContext.Current.CancellationToken);

        Assert.False(result.Success);
        Assert.Equal(ErrorCodes.ArtifactDownloadUnavailable, result.Error);
        Assert.Equal(1, provisioner.Calls);
        Assert.False(Directory.Exists(CacheEntry));
        Assert.Empty(Directory.GetDirectories(CacheRoot, "*staging*", SearchOption.AllDirectories));
        Assert.Equal(vanillaBefore, Snapshot(VanillaRoot));
        Assert.Empty(new InstallRegistry(Path.Combine(AppData, "installs.json")).ForGame(GameId));
    }

    [Fact]
    public async Task A_cancelled_request_creates_no_cache_and_removes_nothing()
    {
        var provisioner = new Provisioner { Cancels = true };
        var service = Service(provisioner);
        var preview = await service.PrepareAsync(Game(), Pack(), TestContext.Current.CancellationToken);
        using var cancelled = new CancellationTokenSource();
        await cancelled.CancelAsync();

        // The guard checks the token first: a cancelled request never provisions and never writes.
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            service.InstallAsync(Game(), Pack(), preview, cancellationToken: cancelled.Token));

        Assert.Equal(0, provisioner.Calls);
        Assert.Null(VanillaTree.Verify(CacheEntry, "steam", Version));
        Assert.False(Directory.Exists(CacheEntry));
        Assert.False(Directory.Exists(Path.Combine(CacheRoot, GameId, "steam")));
        Assert.Empty(new InstallRegistry(Path.Combine(AppData, "installs.json")).ForGame(GameId));
    }

    [Fact]
    public async Task A_plan_naming_another_installation_build_is_refused_before_fetching()
    {
        var provisioner = new Provisioner();
        var service = Service(provisioner);
        var preview = await service.PrepareAsync(Game(), Pack(), TestContext.Current.CancellationToken);

        var result = await service.InstallAsync(Game(), Pack(),
            preview with { BaseManifestId = "2", BaseVersion = "2026.9.29" },
            cancellationToken: TestContext.Current.CancellationToken);

        Assert.False(result.Success);
        Assert.Equal("Catalog.InstallBaseUnverified", result.Error);
        Assert.Equal(0, provisioner.Calls);
        Assert.False(Directory.Exists(CacheEntry));
        Assert.Null(result.Plan);
    }

    // A pin is the pair. A plan whose depot and manifest do not belong together (or a build id
    // dressed up as a manifest) fetches nothing and installs nothing.
    [Theory]
    [InlineData("945362", Manifest)]     // another depot with this depot's manifest
    [InlineData("945361", BuildId)]      // the build id is not a manifest
    [InlineData("945361", null)]         // no manifest at all
    public async Task A_plan_whose_pin_is_not_one_documented_pair_is_refused_before_fetching(string depot, string? manifest)
    {
        var provisioner = new Provisioner();
        var service = Service(provisioner);
        var preview = await service.PrepareAsync(Game(), Pack(), TestContext.Current.CancellationToken);

        var result = await service.InstallAsync(Game(), Pack(),
            preview with { BaseDepotId = depot, BaseManifestId = manifest },
            cancellationToken: TestContext.Current.CancellationToken);

        Assert.False(result.Success);
        Assert.Equal("Catalog.InstallBaseUnverified", result.Error);
        Assert.Equal(0, provisioner.Calls);
        Assert.False(Directory.Exists(CacheEntry));
        Assert.Empty(new InstallRegistry(Path.Combine(AppData, "installs.json")).ForGame(GameId));
    }

    // The game's depot is installed but its manifest is missing, beside a second depot: the game's
    // own files cannot be pinned to any manifest, so nothing is fetched.
    [Fact]
    public async Task A_game_depot_without_a_manifest_beside_another_depot_is_fail_closed()
    {
        WriteAppManifest(("945361", ""), ("945362", "8888888888888888888"));
        var provisioner = new Provisioner();

        var plan = await Service(provisioner).PrepareAsync(Game(), Pack(), TestContext.Current.CancellationToken);

        Assert.False(plan.CanInstall);
        // Not runnable at all: the store is readable, but this installation pins no build.
        Assert.False(plan.CanFetch);
        Assert.Equal("Catalog.InstallBaseUnverified", plan.BlockReason);
        // A blocked preview is not a plan: it names no tree and no runnable step.
        Assert.Equal(Version, plan.BaseVersion);
        Assert.Null(plan.PackageId);
        Assert.Null(plan.PackageGameRoot);
        Assert.Null(plan.PackageStateRoot);
        Assert.Equal(["Catalog.PlanCheck"], plan.Steps);
        Assert.Equal(0, provisioner.Calls);
        // Accepting it fetches nothing either.
        var result = await Service(provisioner).InstallAsync(Game(), Pack(), plan, cancellationToken: TestContext.Current.CancellationToken);
        Assert.False(result.Success);
        Assert.Equal("Catalog.InstallBaseUnverified", result.Error);
        Assert.Equal(0, provisioner.Calls);
        Assert.False(Directory.Exists(CacheEntry));
    }

    [Fact]
    public async Task An_incomplete_fetch_is_never_published()
    {
        var provisioner = new Provisioner { MissingFile = true };
        var service = Service(provisioner);
        var preview = await service.PrepareAsync(Game(), Pack(), TestContext.Current.CancellationToken);

        var result = await service.InstallAsync(Game(), Pack(), preview, cancellationToken: TestContext.Current.CancellationToken);

        // A fetch that is not exactly this installation's build is never published.
        Assert.False(result.Success);
        Assert.Equal("Catalog.InstallBaseUnverified", result.Error);
        Assert.Null(result.Plan);
        Assert.Equal(1, provisioner.Calls);
        Assert.False(Directory.Exists(CacheEntry));
        Assert.Empty(Directory.GetDirectories(CacheRoot, "*staging*", SearchOption.AllDirectories));
        Assert.Empty(new InstallRegistry(Path.Combine(AppData, "installs.json")).ForGame(GameId));
    }

    // A cancel while a provider would still be running: the guard checks the token before it ever
    // constructs the provider, so the run ends cancelled with nothing written and nothing left.
    [Fact]
    public async Task A_cancelled_request_never_reaches_the_provider()
    {
        var provisioner = new Provisioner
        {
            Gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously),
            IgnoresCancellation = true,
        };
        var service = Service(provisioner);
        var preview = await service.PrepareAsync(Game(), Pack(), TestContext.Current.CancellationToken);
        using var cancelled = new CancellationTokenSource();
        await cancelled.CancelAsync();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            service.InstallAsync(Game(), Pack(), preview, cancellationToken: cancelled.Token));

        Assert.Equal(0, provisioner.Calls);
        Assert.False(Directory.Exists(CacheEntry));
        Assert.Null(VanillaTree.Verify(CacheEntry, "steam", Version, Manifest));
        Assert.False(Directory.Exists(Path.Combine(CacheRoot, GameId, "steam")));
        Assert.Empty(new InstallRegistry(Path.Combine(AppData, "installs.json")).ForGame(GameId));
        Assert.True(OnlySeededProfiles());
        provisioner.Gate.TrySetResult();
    }

    private static async Task WaitFor(Func<bool> condition)
    {
        for (var waited = 0; waited < 500 && !condition(); waited++) await Task.Delay(10, TestContext.Current.CancellationToken);
        Assert.True(condition());
    }

    // The page asks two questions: first the fetch of the pinned build (its notice names it), then
    // the full plan; only the second writes a package, beside the game, and ends in "Done".
    [AvaloniaFact(Timeout = 60_000)]
    public async Task The_install_command_fetches_after_consent_then_installs_after_the_second()
    {
        var language = LocalizationService.Instance.CurrentLanguage;
        try
        {
            LocalizationService.Instance.CurrentLanguage = "pl-PL";
            var provisioner = new Provisioner();
            var service = Service(provisioner);
            var vanillaBefore = Snapshot(VanillaRoot);
            var viewModel = new ModpackCatalogViewModel(Game(), AppData, api: null, installer: service, autoLoad: false);
            viewModel.SelectedPack = Pack();

            viewModel.StartInstallCommand.Execute(null);
            await WaitFor(() => viewModel.IsPlanOpen && !viewModel.IsPlanPreparing);
            Assert.True(viewModel.CanConfirmPlan);
            Assert.True(viewModel.HasBaseFetchNotice);
            Assert.Equal(0, provisioner.Calls);

            await viewModel.ConfirmInstallCommand.ExecuteAsync(null);
            await WaitFor(() => viewModel.IsPlanOpen && !viewModel.IsInstallRunning);
            Assert.Equal(1, provisioner.Calls);
            Assert.False(viewModel.HasBaseFetchNotice);
            Assert.Empty(InstallRegistryOf());

            await viewModel.ConfirmInstallCommand.ExecuteAsync(null);
            await WaitFor(() => viewModel.IsDoneOpen && !viewModel.IsInstallRunning);
            Assert.NotEmpty(InstallRegistryOf());
            Assert.Equal(vanillaBefore, Snapshot(VanillaRoot));
        }
        finally { LocalizationService.Instance.CurrentLanguage = language; }
    }

    // With the base already verified there is one question only, and the run ends in "Done".
    [AvaloniaFact(Timeout = 60_000)]
    public async Task The_install_command_installs_from_an_existing_verified_cache()
    {
        var language = LocalizationService.Instance.CurrentLanguage;
        try
        {
            LocalizationService.Instance.CurrentLanguage = "pl-PL";
            ProvisionVerifiedCache();
            var provisioner = new Provisioner();
            var service = Service(provisioner);
            var vanillaBefore = Snapshot(VanillaRoot);
            var viewModel = new ModpackCatalogViewModel(Game(), AppData, api: null, installer: service, autoLoad: false);
            viewModel.SelectedPack = Pack();

            viewModel.StartInstallCommand.Execute(null);
            await WaitFor(() => viewModel.IsPlanOpen && !viewModel.IsPlanPreparing);
            Assert.True(viewModel.CanConfirmPlan);
            Assert.False(viewModel.HasBaseFetchNotice);
            await viewModel.ConfirmInstallCommand.ExecuteAsync(null);
            await WaitFor(() => viewModel.IsDoneOpen && !viewModel.IsInstallRunning);

            Assert.Equal(0, provisioner.Calls);
            Assert.NotEmpty(InstallRegistryOf());
            Assert.Equal(vanillaBefore, Snapshot(VanillaRoot));
        }
        finally { LocalizationService.Instance.CurrentLanguage = language; }
    }



    // A runnable plan over the verified cache: only the disabled package preparation could carry
    // it out, which is what the catalog page must recognise (the service's answer is the same).
    private sealed class PackageOnlyInstaller : IModpackInstallService
    {
        public Task<ModpackInstallPlan> PrepareAsync(GameCatalogItem game, ModpackDefinition pack,
            CancellationToken cancellationToken = default) =>
            Task.FromResult(new ModpackInstallPlan("test", ["Catalog.PlanPrepare"], [], ReadyForExecution: true,
                PackageGameRoot: "/package/game", VanillaCacheDirectory: "/cache/among-us",
                PackageId: "test-package", ProfileId: "test-profile", BaseVersion: "2026.8.18",
                PackageStateRoot: "/package/state"));
        public Task<ModpackInstallResult> InstallAsync(GameCatalogItem game, ModpackDefinition pack,
            ModpackInstallPlan plan, IProgress<double>? progress = null, CancellationToken cancellationToken = default) =>
            Task.FromResult(new ModpackInstallResult(false, "", Phaket.Core.Omrl.ErrorCodes.ArtifactMissing));
    }

    // The catalog page's own resource of that language, as embedded in the app: read from the
    // file, not through the process-wide service another test may have switched.
    private static string CatalogText(string language, string key)
    {
        using var stream = typeof(ModpackCatalogViewModel).Assembly.GetManifestResourceStream(
            $"Phaket.Assets.i18n.{language}.d.catalog.json")!;
        return System.Text.Json.JsonSerializer.Deserialize<Dictionary<string, string>>(stream)![key];
    }

    private IReadOnlyList<InstalledRecipe> InstallRegistryOf() =>
        new InstallRegistry(Path.Combine(AppData, "installs.json")).ForGame(GameId);


    // Several installed depots: the registered content depot and its installed manifest are the
    // pair the fetch asks for, never another depot's build.
    [Fact]
    public async Task Several_installed_depots_still_pin_the_registered_content_depot()
    {
        WriteAppManifest(("945361", Manifest), ("945363", "8888888888888888888"), ("945364", "7777777777777777777"));
        var provisioner = new Provisioner();
        var service = Service(provisioner);

        var preview = await service.PrepareAsync(Game(), Pack(), TestContext.Current.CancellationToken);

        Assert.True(preview.CanFetch);
        Assert.Equal("945361", preview.BaseDepotId);
        Assert.Equal(Manifest, preview.BaseManifestId);
        var fetched = await service.InstallAsync(Game(), Pack(), preview, cancellationToken: TestContext.Current.CancellationToken);
        Assert.True(fetched.Success, fetched.Error);
        Assert.Equal(1, provisioner.Calls);
        Assert.Equal("945361", provisioner.LastDepot);
        Assert.Equal(Manifest, provisioner.LastManifest);
    }

    // No unique pair: the depots are installed but the registry does not name which one holds the
    // game, so no build is picked for the user and nothing is fetched.
    [Fact]
    public async Task Depots_whose_game_depot_the_registry_does_not_name_are_refused()
    {
        WriteAppManifest(("945361", Manifest), ("945363", "8888888888888888888"));
        WriteBuild(depot: "945999");
        var provisioner = new Provisioner();

        var plan = await Service(provisioner).PrepareAsync(Game(), Pack(), TestContext.Current.CancellationToken);
        var result = await Service(provisioner).InstallAsync(Game(), Pack(), plan, cancellationToken: TestContext.Current.CancellationToken);

        Assert.False(plan.CanFetch);
        Assert.Equal("Catalog.InstallBaseUnverified", plan.BlockReason);
        Assert.False(result.Success);
        Assert.Equal("Catalog.InstallBaseUnverified", result.Error);
        Assert.Equal(0, provisioner.Calls);
        Assert.False(Directory.Exists(CacheEntry));
    }

    // The depot is installed without a manifest: there is nothing to pin, so nothing is fetched.
    [Fact]
    public async Task The_registered_depot_without_an_installed_manifest_is_refused()
    {
        WriteAppManifest(("945361", ""), ("945363", "8888888888888888888"));
        var provisioner = new Provisioner();

        var plan = await Service(provisioner).PrepareAsync(Game(), Pack(), TestContext.Current.CancellationToken);
        var result = await Service(provisioner).InstallAsync(Game(), Pack(), plan, cancellationToken: TestContext.Current.CancellationToken);

        Assert.False(plan.CanFetch);
        Assert.Null(plan.BaseManifestId);
        Assert.False(result.Success);
        Assert.Equal(0, provisioner.Calls);
        Assert.False(Directory.Exists(CacheEntry));
    }

    // The registry lists the build id where a manifest belongs: the depot's installed manifest is
    // that same number, and a build id is never a manifest, so the pair is refused.
    [Fact]
    public async Task A_build_id_listed_as_manifest_is_never_accepted_as_the_pin()
    {
        WriteAppManifest(("945361", BuildId));
        WriteBuild(manifest: BuildId);
        var provisioner = new Provisioner();

        var plan = await Service(provisioner).PrepareAsync(Game(), Pack(), TestContext.Current.CancellationToken);
        var result = await Service(provisioner).InstallAsync(Game(), Pack(), plan, cancellationToken: TestContext.Current.CancellationToken);

        Assert.False(plan.CanFetch);
        Assert.False(result.Success);
        Assert.Equal("Catalog.InstallBaseUnverified", result.Error);
        Assert.Equal(0, provisioner.Calls);
        Assert.False(Directory.Exists(CacheEntry));
    }

    // The same refusal when the fetch is a different tree than the installation (a missing file).
    [Fact]
    public async Task A_partly_empty_fetch_leaves_no_entry_and_no_staging()
    {
        var provisioner = new Provisioner { MissingFile = true };
        var service = Service(provisioner);
        var preview = await service.PrepareAsync(Game(), Pack(), TestContext.Current.CancellationToken);

        var result = await service.InstallAsync(Game(), Pack(), preview, cancellationToken: TestContext.Current.CancellationToken);

        // A fetch that is not exactly this installation's build is never published.
        Assert.False(result.Success);
        Assert.Equal("Catalog.InstallBaseUnverified", result.Error);
        Assert.Null(result.Plan);
        Assert.Equal(1, provisioner.Calls);
        Assert.False(Directory.Exists(CacheEntry));
        Assert.Empty(Directory.GetDirectories(CacheRoot, "*staging*", SearchOption.AllDirectories));
        Assert.Empty(new InstallRegistry(Path.Combine(AppData, "installs.json")).ForGame(GameId));
    }

    // PAK-146 preview notice: both languages, the exact build.
    [AvaloniaFact(Timeout = 30_000)]
    public async Task Preview_notice_is_bilingual_and_names_the_pinned_build()
    {
        var plan = await Service(new Provisioner()).PrepareAsync(Game(), Pack(), TestContext.Current.CancellationToken);
        var language = LocalizationService.Instance.CurrentLanguage;
        try
        {
            foreach (var (locale, expected) in new[]
            {
                ("pl-PL", "Pobranie dokładnej wersji gry"),
                ("en", "Downloading the exact game version"),
            })
            {
                LocalizationService.Instance.CurrentLanguage = locale;
                Assert.Contains(expected, LocalizationService.Instance["Catalog.PlanBaseFetch"]);
                // The consent text exists in both languages and names no other build.
                Assert.NotEmpty(LocalizationService.Instance["Catalog.InstallBaseFetchRequired"]);
                Assert.NotEmpty(LocalizationService.Instance["Catalog.InstallBaseFetchPinned"]);
                // The fetch runs in 0.1: the notice names the consent and promises the game stays untouched.
                Assert.Contains(locale == "en" ? "stays untouched" : "pozostaje nietknięta",
                    LocalizationService.Instance["Catalog.InstallBaseFetchRequired"]);
                // A plan that no longer matches the verified cache is retried, not final (fetch runs in 0.1).
                Assert.Contains(locale == "en" ? "Try again" : "Spróbuj ponownie",
                    LocalizationService.Instance["Catalog.InstallBaseFetchUnavailable"]);
                Assert.Contains("2026.8.18", plan.Steps.Single(step => step.StartsWith("Catalog.PlanBaseFetch", StringComparison.Ordinal)));
            }
        }
        finally { LocalizationService.Instance.CurrentLanguage = language; }
    }
}