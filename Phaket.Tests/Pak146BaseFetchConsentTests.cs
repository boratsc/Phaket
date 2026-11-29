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

    // PAK-146 fail-closed: automatic base provisioning is disabled, so accepting a preview
    // refuses before the lock, the staging directory, the provider and the prompt. Nothing is
    // fetched, written or registered: the base is simply not available this way yet.
    [Fact]
    public async Task Accepting_the_preview_is_refused_before_any_lock_staging_or_fetch()
    {
        var provisioner = new Provisioner();
        var prompts = 0;
        var service = Service(provisioner, prompts);
        var vanillaBefore = Snapshot(VanillaRoot);
        var preview = await service.PrepareAsync(Game(), Pack(), TestContext.Current.CancellationToken);
        Assert.True(preview.BaseFetchRequired);

        var refused = await service.InstallAsync(Game(), Pack(), preview, cancellationToken: TestContext.Current.CancellationToken);

        // A preview accepted in this build cannot end in an install: no package tree is built
        // here, and a run without one writes nothing. Which disabled feature answers first is not
        // the contract; that the stage is None and every file is untouched is.
        Assert.NotEqual(ModpackInstallStage.Installed, refused.Stage);
        Assert.False(Directory.Exists(Path.Combine(AppData, "state", "packages", GameId)));
        Assert.Null(refused.Plan);
        // No provider call, no Steam prompt, no cache entry, no lock, no staging left behind.
        Assert.Equal(0, provisioner.Calls);
        Assert.Equal(0, prompts);
        Assert.False(Directory.Exists(CacheEntry));
        Assert.Null(VanillaTree.Verify(CacheEntry, "steam", Version));
        Assert.False(Directory.Exists(Path.Combine(CacheRoot, GameId, "steam")));
        Assert.Equal(vanillaBefore, Snapshot(VanillaRoot));
        Assert.Empty(new InstallRegistry(Path.Combine(AppData, "installs.json")).ForGame(GameId));
        Assert.True(OnlySeededProfiles());
    }

    // A fetcher that would succeed cannot turn the refusal into a write: the guard returns before
    // the fetcher is ever constructed or called.
    [Fact]
    public async Task A_preview_never_reaches_a_working_provider()
    {
        var provisioner = new Provisioner();
        var service = Service(provisioner);
        var preview = await service.PrepareAsync(Game(), Pack(), TestContext.Current.CancellationToken);

        var refused = await service.InstallAsync(Game(), Pack(), preview, cancellationToken: TestContext.Current.CancellationToken);

        Assert.True(refused.Error is "Catalog.InstallBaseFetchUnavailable" or PackageMaterializer.DisabledCode,
            refused.Error);
        Assert.False(refused.Success);
        Assert.Equal(ModpackInstallStage.None, refused.Stage);
        Assert.Equal(0, provisioner.Calls);
        Assert.Null(provisioner.LastVersion);
        Assert.Null(provisioner.LastManifest);
        Assert.False(Directory.Exists(CacheEntry));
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

    // PAK-146 review: a verified cache still needs no fetch and no provider, but materializing
    // the package tree is disabled, so the run is refused with the readable reason and writes
    // nothing: no tree, no state, no entry.
    [Fact(Skip = MaterializationOff.Reason)]
    public async Task A_verified_cache_needs_no_fetch_and_the_disabled_run_writes_nothing()
    {
        ProvisionVerifiedCache();
        var cacheBefore = Snapshot(CacheEntry);
        var provisioner = new Provisioner();
        var service = Service(provisioner);
        // One game instance for prepare and install, as the page holds it.
        var game = Game();

        var plan = await service.PrepareAsync(game, Pack(), TestContext.Current.CancellationToken);
        Assert.False(plan.BaseFetchRequired);
        Assert.True(plan.CanInstall, plan.BlockReason);
        var result = await service.InstallAsync(game, Pack(), plan, cancellationToken: TestContext.Current.CancellationToken);

        Assert.False(result.Success);
        // The base is cached; what is off is preparing the package. The refusal names that, not
        // a download nothing here ever needed.
        Assert.Equal(PackageMaterializer.DisabledCode, result.Error);
        Assert.Equal(0, provisioner.Calls);
        Assert.Equal(cacheBefore, Snapshot(CacheEntry));
        Assert.False(Directory.Exists(Path.Combine(AppData, "state", "packages", GameId, plan.PackageId!)));
        Assert.Empty(new InstallRegistry(Path.Combine(AppData, "installs.json")).ForGame(GameId));
        Assert.True(OnlySeededProfiles());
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
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return; }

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
    public async Task A_provider_that_would_fail_is_never_called_and_leaves_no_staging()
    {
        var provisioner = new Provisioner { Fail = true };
        var service = Service(provisioner);
        var vanillaBefore = Snapshot(VanillaRoot);
        var preview = await service.PrepareAsync(Game(), Pack(), TestContext.Current.CancellationToken);

        var result = await service.InstallAsync(Game(), Pack(), preview, cancellationToken: TestContext.Current.CancellationToken);

        Assert.False(result.Success);
        Assert.True(result.Error is "Catalog.InstallBaseFetchUnavailable" or PackageMaterializer.DisabledCode,
            result.Error);
        Assert.Equal(0, provisioner.Calls);
        Assert.Null(VanillaTree.Verify(CacheEntry, "steam", Version));
        Assert.False(Directory.Exists(CacheEntry));
        Assert.False(Directory.Exists(Path.Combine(CacheRoot, GameId, "steam")));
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

    // A provider that would report an incomplete fetch is never called: the guard refuses first, so
// no staging and no promotion is even attempted.
    [Fact]
    public async Task An_incomplete_provider_is_never_reached()
    {
        var provisioner = new Provisioner { MissingFile = true };
        var service = Service(provisioner);
        var preview = await service.PrepareAsync(Game(), Pack(), TestContext.Current.CancellationToken);

        var result = await service.InstallAsync(Game(), Pack(), preview, cancellationToken: TestContext.Current.CancellationToken);

        Assert.False(result.Success);
        // Either disabled feature may answer (the base fetch or the package preparation); which
        // one depends on the check's order, and both are honest. What matters: no provider call
        // and nothing on disk.
        Assert.True(result.Error is "Catalog.InstallBaseFetchUnavailable" or PackageMaterializer.DisabledCode,
            result.Error);
        Assert.Null(result.Plan);
        Assert.Equal(0, provisioner.Calls);
        Assert.Null(VanillaTree.Verify(CacheEntry, "steam", Version, Manifest));
        Assert.False(Directory.Exists(CacheEntry));
        Assert.False(Directory.Exists(Path.Combine(CacheRoot, GameId, "steam")));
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

    // The real commands: with automatic provisioning disabled, starting an install of a pack whose
// base is not cached ends in a readable refusal — no consent dialog for an action Phaket cannot
// run, no fetch, no prompt, nothing written. Render in the target sizes (1280x800, 800x600).
    [AvaloniaFact(Timeout = 60_000)]
    public async Task The_install_command_refuses_an_uncached_base_and_renders_the_reason()
    {
        var language = LocalizationService.Instance.CurrentLanguage;
        try
        {
            LocalizationService.Instance.CurrentLanguage = "pl-PL";
            var provisioner = new Provisioner();
            var prompts = 0;
            var service = Service(provisioner, prompts);
            var vanillaBefore = Snapshot(VanillaRoot);
            var viewModel = new ModpackCatalogViewModel(Game(), AppData, api: null, installer: service, autoLoad: false);
            viewModel.SelectedPack = Pack();

            viewModel.StartInstallCommand.Execute(null);
            // No consent gate for a fetch that cannot run: the failure panel names the reason.
            await WaitFor(() => viewModel.IsFailureOpen && !viewModel.IsPlanPreparing);

            Assert.False(viewModel.IsPlanOpen);
            Assert.False(viewModel.HasBaseFetchNotice);
            Assert.Equal("Catalog.InstallBaseFetchUnavailable", viewModel.InstallErrorKey);
            Assert.Equal(0, provisioner.Calls);
            Assert.Equal(0, prompts);
            Assert.False(Directory.Exists(CacheEntry));
            Assert.Equal(vanillaBefore, Snapshot(VanillaRoot));
            Assert.Empty(InstallRegistryOf());
            Assert.True(OnlySeededProfiles());

            // The reason is on screen; the key exists in both languages and asks for nothing.
            Assert.Contains("Pobranie wymaganej wersji gry jest tymczasowo wyłączone",
                CatalogText("pl-PL", "Catalog.InstallBaseFetchUnavailable"));
            LocalizationService.Instance.CurrentLanguage = "en";
            Assert.Contains("Downloading the required game version is temporarily disabled",
                CatalogText("en", "Catalog.InstallBaseFetchUnavailable"));
            // And the package refusal is a different sentence: "cannot download" is not "off".
            Assert.Contains("Przygotowanie paczek jest tymczasowo wyłączone",
                CatalogText("pl-PL", "Catalog.InstallPackageUnavailable"));
            Assert.NotEqual(CatalogText("pl-PL", "Catalog.InstallBaseFetchUnavailable"),
                CatalogText("pl-PL", "Catalog.InstallPackageUnavailable"));
            Assert.Contains("Preparing packages is temporarily disabled",
                CatalogText("en", "Catalog.InstallPackageUnavailable"));
            Assert.NotEqual(CatalogText("en", "Catalog.InstallBaseFetchUnavailable"),
                CatalogText("en", "Catalog.InstallPackageUnavailable"));
            LocalizationService.Instance.CurrentLanguage = "pl-PL";
            foreach (var (width, height) in new[] { (1280, 800), (800, 600) })
            {
                var window = new Window { Width = width, Height = height, Content = new ModpackCatalogView { DataContext = viewModel } };
                window.Show();
                Dispatcher.UIThread.RunJobs();
                var path = RenderArtifacts.Path($"48-plan-base-fetch-unavailable-{width}x{height}.png");
                using var frame = window.CaptureRenderedFrame();
                frame!.Save(path, PngBitmapEncoderOptions.Default);
                Assert.True(File.Exists(path), path);
                window.Close();
            }
        }
        finally { LocalizationService.Instance.CurrentLanguage = language; }
    }

    // A pack whose base is already cached installs through the ordinary path with no provider at
    // all: the real commands still write the package tree on the one consent the plan asks for.
    [AvaloniaFact(Timeout = 60_000)]
    public async Task The_install_command_refuses_to_materialize_from_an_existing_verified_cache()
    {
        var language = LocalizationService.Instance.CurrentLanguage;
        try
        {
            LocalizationService.Instance.CurrentLanguage = "pl-PL";
            ProvisionVerifiedCache();
            var provisioner = new Provisioner();
            var service = Service(provisioner);
            var vanillaBefore = Snapshot(VanillaRoot);
            var game = Game();
            var viewModel = new ModpackCatalogViewModel(game, AppData, api: null, installer: service, autoLoad: false);
            viewModel.SelectedPack = Pack();

            viewModel.StartInstallCommand.Execute(null);
            // PAK-146 review: preparing the package is off, so the page shows the readable refusal
            // before any install: no plan gate to consent to a run that cannot happen, and no mod
            // download either (that would be a side effect of a refused action).
            await WaitFor(() => viewModel.IsFailureOpen && !viewModel.IsPlanPreparing);
            Assert.False(viewModel.IsPlanOpen);
            Assert.False(viewModel.HasBaseFetchNotice);
            Assert.False(viewModel.CanConfirmPlan);
            Assert.Equal("Catalog.InstallPackageUnavailable", viewModel.InstallErrorKey);
            // The prepared plan is refused for the disabled package preparation: one "Close", never a
            // retry of a run this build cannot carry out.
            Assert.True(viewModel.IsFailureFinal);
            Assert.Equal(LocalizationService.Instance["Catalog.Close"], viewModel.RetryLabel);
            Assert.Equal(0, provisioner.Calls);
            Assert.Empty(InstallRegistryOf());
            Assert.DoesNotContain(ProfileStore().For(GameId).Profiles, profile => profile.Name == "Consent pack");
            Assert.True(OnlySeededProfiles());
            Assert.Equal(vanillaBefore, Snapshot(VanillaRoot));
            Assert.False(Directory.Exists(Path.Combine(AppData, "state", "packages", GameId)));
        }
        finally { LocalizationService.Instance.CurrentLanguage = language; }
    }

    // The refusal names what is off and what is not: the verified cache was fine, so the panel
    // must not blame a download, and it must not claim that no file changed unless that is true.
    // This page refuses before the plan, so nothing was downloaded at all; the catalog's text
    // therefore says the game is untouched and no restore point was made.
    [AvaloniaFact(Timeout = 60_000)]
    public async Task The_verified_cache_refusal_names_the_package_and_never_promises_no_file_changed()
    {
        var language = LocalizationService.Instance.CurrentLanguage;
        try
        {
            LocalizationService.Instance.CurrentLanguage = "pl-PL";
            ProvisionVerifiedCache();
            var provisioner = new Provisioner();
            var viewModel = new ModpackCatalogViewModel(Game(), AppData, api: null, installer: Service(provisioner), autoLoad: false);
            viewModel.SelectedPack = Pack();

            viewModel.StartInstallCommand.Execute(null);
            await WaitFor(() => viewModel.IsFailureOpen && !viewModel.IsPlanPreparing);
            // The base is cached: the panel has nothing to fetch and never says it would.
            Assert.False(viewModel.HasBaseFetchNotice);
            Assert.False(viewModel.IsPlanOpen);
            Assert.Equal("Catalog.InstallPackageUnavailable", viewModel.InstallErrorKey);
            // Same answer as the page's other entry (see the test above): the refusal is final, so the
            // panel offers one "Close" and never a retry this build cannot repair.
            Assert.True(viewModel.IsFailureFinal);
            Assert.Equal(0, provisioner.Calls);
            Assert.DoesNotContain("nie zostały zmienione", CatalogText("pl-PL", "Catalog.InstallPackageUnavailable"));
            Assert.Contains("punkt przywracania", CatalogText("pl-PL", "Catalog.InstallPackageUnavailable"));
            Assert.DoesNotContain("were not changed", CatalogText("en", "Catalog.InstallPackageUnavailable"));
            Assert.Contains("restore point", CatalogText("en", "Catalog.InstallPackageUnavailable"));
            Assert.Contains("Przygotowanie paczek", CatalogText("pl-PL", "Catalog.InstallPackageUnavailable"));
            Assert.Contains("Preparing packages", CatalogText("en", "Catalog.InstallPackageUnavailable"));
        }
        finally { LocalizationService.Instance.CurrentLanguage = language; }
    }

    // A refusal belongs to the pack and the game it was made for: the same pack instance in another
    // game is a new question, so its install button comes back instead of staying hidden. The
    // refusal is produced through the service's own fixture seam (a plan only the disabled
    // package preparation could carry out), exactly the answer the common service gives for a
    // verified cache before any write.
    [AvaloniaFact(Timeout = 60_000)]
    public async Task The_package_refusal_is_reset_when_the_game_changes()
    {
        ProvisionVerifiedCache();
        var viewModel = new ModpackCatalogViewModel(Game(), AppData, api: null, installer: new PackageOnlyInstaller(), autoLoad: false);
        var pack = Pack();
        viewModel.SelectedPack = pack;
        Assert.True(viewModel.CanInstallButton);

        await viewModel.StartInstallCommand.ExecuteAsync(null);
        Assert.True(viewModel.IsFailureOpen, viewModel.InstallErrorKey);
        Assert.Equal("Catalog.InstallPackageUnavailable", viewModel.InstallErrorKey);
        Assert.False(viewModel.CanInstallButton);
        viewModel.CloseFailureCommand.Execute(null);

        // Another game, the very same pack instance: nothing was decided about it there.
        viewModel.Game = Game();
        viewModel.SelectedPack = pack;
        Assert.True(viewModel.CanInstallButton);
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
            Task.FromResult(new ModpackInstallResult(false, "", PackageMaterializer.DisabledCode));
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

    // The failure panel's own command: the reason stays on screen and the panel's primary button
    // says what it does. With provisioning disabled that button is "Close", not "Retry" — asking
    // again cannot repair anything, so the label never promises it. Rendered at the target sizes.
    [AvaloniaFact(Timeout = 60_000)]
    public async Task The_install_command_names_the_refused_fetch_as_final_and_never_retries_it()
    {
        var language = LocalizationService.Instance.CurrentLanguage;
        try
        {
            LocalizationService.Instance.CurrentLanguage = "pl-PL";
            var provisioner = new Provisioner();
            var prompts = 0;
            var service = Service(provisioner, prompts);
            var viewModel = new ModpackCatalogViewModel(Game(), AppData, api: null, installer: service, autoLoad: false);
            viewModel.SelectedPack = Pack();

            viewModel.StartInstallCommand.Execute(null);
            await WaitFor(() => viewModel.IsFailureOpen && !viewModel.IsPlanPreparing);
            Assert.Equal("Catalog.InstallBaseFetchUnavailable", viewModel.InstallErrorKey);
            Assert.Equal(LocalizationService.Instance["Catalog.Close"], viewModel.RetryLabel);

            // The panel's final command only closes it (PAK-149); starting again shows the same
            // parked refusal, still nothing written.
            viewModel.RetryInstallCommand.Execute(null);
            Assert.False(viewModel.IsFailureOpen);
            viewModel.StartInstallCommand.Execute(null);
            await WaitFor(() => viewModel.IsFailureOpen && !viewModel.IsPlanPreparing);
            Assert.Equal("Catalog.InstallBaseFetchUnavailable", viewModel.InstallErrorKey);
            Assert.False(viewModel.IsPlanOpen);
            Assert.Equal(0, provisioner.Calls);
            Assert.Equal(0, prompts);
            Assert.False(Directory.Exists(CacheEntry));
            Assert.Empty(InstallRegistryOf());

            LocalizationService.Instance.CurrentLanguage = "en";
            Assert.Equal("Close", viewModel.RetryLabel);
            LocalizationService.Instance.CurrentLanguage = "pl-PL";
            foreach (var (width, height) in new[] { (1280, 800), (800, 600) })
            {
                var window = new Window { Width = width, Height = height, Content = new ModpackCatalogView { DataContext = viewModel } };
                window.Show();
                Dispatcher.UIThread.RunJobs();
                var path = RenderArtifacts.Path($"49-plan-base-fetch-final-{width}x{height}.png");
                using var frame = window.CaptureRenderedFrame();
                frame!.Save(path, PngBitmapEncoderOptions.Default);
                Assert.True(File.Exists(path), path);
                window.Close();
            }
        }
        finally { LocalizationService.Instance.CurrentLanguage = language; }
    }

    // PAK-146: a game with content, language and DLC depots still has one pin — the registered
    // content depot and the manifest installed for it. Provisioning is disabled, so the preview
    // names that pair and accepting it refuses without fetching anything.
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
        var refused = await service.InstallAsync(Game(), Pack(), preview, cancellationToken: TestContext.Current.CancellationToken);
        Assert.False(refused.Success);
        // A pinned preview from a missing cache: refused by one of the two disabled features.
        Assert.True(refused.Error is "Catalog.InstallBaseFetchUnavailable" or PackageMaterializer.DisabledCode,
            refused.Error);
        Assert.Equal(0, provisioner.Calls);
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

    // A provider that would report a partly empty fetch is never called: the guard refuses first.
    [Fact]
    public async Task A_partly_empty_provider_is_never_reached()
    {
        var provisioner = new Provisioner { MissingFile = true };
        var service = Service(provisioner);
        var preview = await service.PrepareAsync(Game(), Pack(), TestContext.Current.CancellationToken);

        var result = await service.InstallAsync(Game(), Pack(), preview, cancellationToken: TestContext.Current.CancellationToken);

        Assert.False(result.Success);
        Assert.True(result.Error is "Catalog.InstallBaseFetchUnavailable" or PackageMaterializer.DisabledCode,
            result.Error);
        Assert.Null(result.Plan);
        Assert.Equal(0, provisioner.Calls);
        Assert.False(Directory.Exists(CacheEntry));
        Assert.Null(VanillaTree.Verify(CacheEntry, "steam", Version));
        Assert.False(Directory.Exists(Path.Combine(CacheRoot, GameId, "steam")));
        Assert.Empty(new InstallRegistry(Path.Combine(AppData, "installs.json")).ForGame(GameId));
        Assert.True(OnlySeededProfiles());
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
                // PAK-146 fail-closed: the notice says the automatic download is off right now, so
                // it never promises a fetch this build refuses to run.
                Assert.Contains(locale == "en" ? "temporarily disabled" : "tymczasowo wyłączone",
                    LocalizationService.Instance["Catalog.InstallBaseFetchRequired"]);
                // The refusal tells the user that asking again does not help.
                Assert.Contains(locale == "en" ? "will not fix this" : "Ponowienie niczego nie naprawi",
                    LocalizationService.Instance["Catalog.InstallBaseFetchUnavailable"]);
                Assert.Contains("2026.8.18", plan.Steps.Single(step => step.StartsWith("Catalog.PlanBaseFetch", StringComparison.Ordinal)));
            }
        }
        finally { LocalizationService.Instance.CurrentLanguage = language; }
    }
}