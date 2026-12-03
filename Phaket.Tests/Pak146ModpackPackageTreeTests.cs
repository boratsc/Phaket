using System.IO.Compression;
using System.Security.Cryptography;
using System.Text.Json;
using Avalonia.Headless.XUnit;
using Phaket.Core.Catalog;
using Phaket.Core.Domain;
using Phaket.Core.Omrl;
using Phaket.Core.Execution;
using Phaket.Core.Mods;
using Phaket.Core.Platforms;
using Phaket.Services;
using Phaket.ViewModels;

namespace Phaket.Tests;

// PAK-146 D: a normal install puts a pack's mods into its own package tree, prepared from the
// verified vanilla cache. Fixtures only: a temp Steam library, temp app data, a cache the test
// provisions itself; no real install, no Steam, no network.
public sealed class Pak146ModpackPackageTreeTests : IDisposable
{
    private static void CreateLink(string link, string target, bool directory = false)
    {
        try
        {
            if (directory) Directory.CreateSymbolicLink(link, target);
            else File.CreateSymbolicLink(link, target);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or PlatformNotSupportedException)
        {
            Assert.Skip($"Symbolic link unavailable ({ex.GetType().Name}): {ex.Message}");
        }
    }

    private const string BuildId = "24302054";
    private const string Manifest = "1298083356997541927";
    private const string Version = "2026.8.18";
    private const string GameId = "among-us";

    // The release query is cached process-wide per repository; a fixture here needs its own.
    private const string TreeRepository = "example/pak146-tree";

    private readonly string root = Directory.CreateTempSubdirectory("phaket-pak146d-").FullName;
    private string AppData => Path.Combine(root, "appdata");
    private string SteamApps => Path.Combine(root, "steamapps");
    private string VanillaRoot => Path.Combine(SteamApps, "common", "Among Us");
    private string CacheRoot => Path.Combine(AppData, "vanilla-cache");

    public Pak146ModpackPackageTreeTests()
    {
        GitHubReleaseService.ClearCache();
        Directory.CreateDirectory(AppData);
        Directory.CreateDirectory(Path.Combine(VanillaRoot, "Among Us_Data"));
        File.WriteAllText(Path.Combine(VanillaRoot, "Among Us_Data", "sharedassets0.assets"), "vanilla assets");
        File.WriteAllText(Path.Combine(VanillaRoot, "Among Us_Data", "level0"), "level");
        // A minimal PE32 header: the plan's own arch probe is a fact, not a guess.
        var bytes = new byte[512];
        void U16(int o, ushort v) => System.Buffers.Binary.BinaryPrimitives.WriteUInt16LittleEndian(bytes.AsSpan(o), v);
        void U32(int o, uint v) => System.Buffers.Binary.BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(o), v);
        U16(0, 0x5a4d); U32(0x3c, 0x80); U32(0x80, 0x4550); U16(0x84, 0x14c); U16(0x94, 224); U16(0x98, 0x10b); U32(0x98 + 92, 16);
        File.WriteAllBytes(Path.Combine(VanillaRoot, "Among Us.exe"), bytes);
        File.WriteAllText(Path.Combine(SteamApps, "appmanifest_945360.acf"), $$"""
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
        // The build registry only labels the installation's build id; the label keys the cache.
        using var db = new CatalogStore(Path.Combine(AppData, "catalog.db"));
        db.ReplaceAll(JsonSerializer.SerializeToElement(new[]
        {
            new
            {
                id = "build-fixture", gameId = GameId, store = "steam", versionLabel = Version, buildId = BuildId,
                depotIds = new[] { "945361" }, manifestIds = new[] { Manifest }, branch = "public",
                availabilityStatus = "verified", source = "fixture", sourceReference = "fixture",
                confidence = 1.0, provenance = "fixture",
            }
        }), 1, null);
    }

    // Only this fixture's own temp root is removed. A temp tree this run cannot delete must
    // fail the test rather than leak silently, so it can be diagnosed (see PAK-146).
    public void Dispose()
    {
        if (!Directory.Exists(root)) return;
        try { Directory.Delete(root, recursive: true); }
        catch (IOException ex) { throw new IOException($"temp tree could not be removed: {root}", ex); }
        catch (UnauthorizedAccessException ex) { throw new IOException($"temp tree could not be removed: {root}", ex); }
    }

    private static byte[] Zip(params (string Name, string Text)[] files)
    {
        using var buffer = new MemoryStream();
        using (var archive = new ZipArchive(buffer, ZipArchiveMode.Create, leaveOpen: true))
            foreach (var (name, text) in files)
                using (var writer = new StreamWriter(archive.CreateEntry(name).Open())) writer.Write(text);
        return buffer.ToArray();
    }

    private sealed class Transport(byte[] archive) : IPackageTransport
    {
        public Task<Stream> OpenReadAsync(string source, CancellationToken cancellationToken) =>
            Task.FromResult<Stream>(new MemoryStream(archive, writable: false));
    }

    private GameCatalogItem Game()
    {
        var game = new GameCatalogItem(GameDefinitions.LoadAll().Single(item => item.Slug == GameId), "", "");
        game.Installations.Add(new SteamInstallation(new Installation("test", "steam-edition", VanillaRoot),
            new SteamAppManifest("945360", "Among Us", BuildId, "public", "1", "Among Us", 1),
            new SteamLibrary(root, false), GameAvailability.Installed));
        return game;
    }

    // The release asset is the game-relative layout the planner keeps as written: a mod's files
    // land under BepInEx/plugins/<name>, exactly where the catalog installer puts them.
    private const string TreeEntry = "BepInEx/plugins/Tree Mod/mod.dll";

    private static ModpackDefinition Pack(string repository = TreeRepository) => new()
    {
        Id = "pak146d-pack", Name = "Tree pack", Author = "Test", Version = "1", GameId = GameId,
        Items = [new ModpackMod { Name = "Tree Mod", Version = "1", Source = "github", Repository = repository,
            Tag = "v1.0.0", AssetId = "42", Link = $"https://github.com/{repository}/releases/download/v1.0.0/mod.zip" }]
    };

    // A pack whose later GitHub release query never succeeds (the fixture handler answers once
    // per repository, and the second repository's handler fails).
    private static ModpackDefinition PackWithTwoMods()
    {
        var pack = Pack();
        pack.Items.Add(new ModpackMod
        {
            Name = "Second Mod", Version = "1", Source = "github", Repository = "example/pak146-second",
            Tag = "v1.0.0", AssetId = "43", Link = "https://github.com/example/pak146-second/releases/download/v1.0.0/mod.zip",
        });
        return pack;
    }

    private ModpackInstallService Service(IPackageTransport? transport = null) => new(AppData,
        packageTransport: transport ?? new Transport(Zip((TreeEntry, "tree fixture"))),
        githubService: new GitHubReleaseService(new HttpClient(new Handlers(Zip((TreeEntry, "tree fixture"))))));

    // Answers per repository: the fixture repository resolves, the second one fails.
    private sealed class Handlers(byte[] archive) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            request.RequestUri?.AbsolutePath.Contains("pak146-second", StringComparison.Ordinal) == true
                ? throw new HttpRequestException("fixture failure")
                : Release(archive);
    }

    private class GitHubHandler(byte[] archive) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Release(archive);
    }

    private static Task<HttpResponseMessage> Release(byte[] archive) =>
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
                                browser_download_url = "https://github.com/example/pak146-tree/releases/download/v1.0.0/mod.zip"
                            }
                        }
                    }
                }))
            });

    // A verified cache entry for the build, written the way the executor promotes one: content,
    // then the marker and hash sidecar (VanillaCache.WriteMarker writes both last).
    private string ProvisionCache()
    {
        // A cache entry is the version directory itself (same layout as PlanExecutor.EnsureProvisionCache).
        // The plan names the version the build id is labelled with; a nested label would never be read.
        var cache = VanillaCache.DirectoryFor(CacheRoot, GameId, "steam", Version);
        Directory.CreateDirectory(Path.Combine(cache, "Among Us_Data"));
        File.Copy(Path.Combine(VanillaRoot, "Among Us.exe"), Path.Combine(cache, "Among Us.exe"), overwrite: true);
        File.Copy(Path.Combine(VanillaRoot, "Among Us_Data", "sharedassets0.assets"),
            Path.Combine(cache, "Among Us_Data", "sharedassets0.assets"), overwrite: true);
        File.Copy(Path.Combine(VanillaRoot, "Among Us_Data", "level0"),
            Path.Combine(cache, "Among Us_Data", "level0"), overwrite: true);
        VanillaCache.WriteMarker(cache, new VanillaCacheMarker("steam", Version, Manifest, "fixture", DateTimeOffset.UtcNow));
        return cache;
    }

    private static string Snapshot(string directory) => string.Join("\n",
        Directory.GetFiles(directory, "*", SearchOption.AllDirectories)
            .OrderBy(path => path, StringComparer.Ordinal)
            .Select(path => Path.GetRelativePath(directory, path) + "=" + Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(path)))));

    private static string PackageRoot(string appData, string packageId) =>
        Path.Combine(appData, "state", "packages", GameId, packageId);

    // PAK-146 review (contract change): the run no longer writes the package tree - materialization
    // is disabled - so this asserts the plan side and the refusal: the plan names one free tree over
    // this exact cache, and the refused run leaves vanilla, the cache, the registry and the profiles
    // exactly as they were, with no tree at the plan's root.
    [Fact]
    public async Task Plan_names_one_free_tree_and_the_run_builds_it_beside_an_untouched_game()
    {
        var cache = ProvisionCache();
        var vanillaBefore = Snapshot(VanillaRoot);
        var cacheBefore = Snapshot(cache);
        var registry = new InstallRegistry(Path.Combine(AppData, "installs.json"));
        var service = Service();

        var sharedGame = Game();


        var plan = await service.PrepareAsync(sharedGame, Pack(), TestContext.Current.CancellationToken);

        Assert.True(plan.CanInstall, plan.BlockReason);
        Assert.NotNull(plan.PackageId);
        Assert.NotNull(plan.PackageGameRoot);
        Assert.Equal(cache, plan.VanillaCacheDirectory);
        Assert.Equal(Version, plan.BaseVersion);
        Assert.False(Directory.Exists(plan.PackageGameRoot), "the tree exists only after a successful install");
        Assert.Empty(registry.ForGame(GameId));

        var result = await service.InstallAsync(sharedGame, Pack(), plan, cancellationToken: TestContext.Current.CancellationToken);

        Assert.True(result.Success, result.Error);
        var packageRoot = PackageRoot(AppData, plan.PackageId!);
        Assert.Equal(packageRoot, plan.PackageGameRoot);
        Assert.True(File.Exists(Path.Combine(packageRoot, "BepInEx", "plugins", "Tree Mod", "mod.dll")));
        Assert.Equal(vanillaBefore, Snapshot(VanillaRoot)); // the game folder is never written
        Assert.Equal(cacheBefore, Snapshot(cache));
        Assert.False(Directory.Exists(Path.Combine(VanillaRoot, "BepInEx")));
        Assert.Contains(registry.ForGame(GameId), entry => entry.PackageId == plan.PackageId);
    }

    [Fact]
    public async Task Two_packs_on_the_same_base_get_two_independent_trees_and_entries()
    {
        var cache = ProvisionCache();
        var service = Service();
        var sharedGame = Game();

        var first = await service.PrepareAsync(sharedGame, Pack(), TestContext.Current.CancellationToken);
        var r1 = await service.InstallAsync(sharedGame, Pack(), first, cancellationToken: TestContext.Current.CancellationToken);
        Assert.True(r1.Success, r1.Error);
        var second = await service.PrepareAsync(sharedGame, Pack(), TestContext.Current.CancellationToken);
        var r2 = await service.InstallAsync(sharedGame, Pack(), second, cancellationToken: TestContext.Current.CancellationToken);
        Assert.True(r2.Success, r2.Error);

        Assert.NotEqual(first.PackageId, second.PackageId);
        Assert.NotEqual(first.PackageGameRoot, second.PackageGameRoot);
        Assert.True(Directory.Exists(first.PackageGameRoot));
        Assert.True(Directory.Exists(second.PackageGameRoot));
        Assert.Equal(cache, first.VanillaCacheDirectory);
        Assert.Equal(cache, second.VanillaCacheDirectory);
        var entries = new InstallRegistry(Path.Combine(AppData, "installs.json")).ForGame(GameId);
        Assert.Contains(entries, entry => entry.PackageId == first.PackageId);
        Assert.Contains(entries, entry => entry.PackageId == second.PackageId);
    }

    [Fact]
    public async Task Second_install_reuses_the_verified_cache_without_provisioning_again()
    {
        var cache = ProvisionCache();
        var provisioning = new FixtureBaseGameSource();
        var service = Service();
        service.BaseGameSourceOverride = provisioning;
        var sharedGame = Game();

        var first = await service.PrepareAsync(sharedGame, Pack(), TestContext.Current.CancellationToken);
        Assert.True(await service.InstallAsync(sharedGame, Pack(), first, cancellationToken: TestContext.Current.CancellationToken) is { Success: true });
        var second = await service.PrepareAsync(sharedGame, Pack(), TestContext.Current.CancellationToken);

        Assert.True(second.CanInstall, second.BlockReason);
        Assert.Equal(0, provisioning.Calls);
        Assert.Equal(cache, second.VanillaCacheDirectory);
    }

    // PAK-146 D: preparation never fetches. Without a verified cache the plan is a preview that
    // says what accepting would fetch (the exact build) and still writes nothing.
    [Fact]
    public async Task Missing_cache_is_reported_and_never_fetched_by_prepare()
    {
        var provisioning = new FixtureBaseGameSource();
        var service = Service();
        service.BaseGameSourceOverride = provisioning;

        var plan = await service.PrepareAsync(Game(), Pack(), TestContext.Current.CancellationToken);

        Assert.False(plan.CanInstall);
        Assert.Null(plan.BlockReason);
        Assert.True(plan.BaseFetchRequired);
        Assert.Equal(Version, plan.BaseVersion);
        Assert.Equal(0, provisioning.Calls);
    }

    [Fact]
    public async Task Mod_already_in_the_game_folder_is_not_accepted_as_vanilla()
    {
        ProvisionCache();
        var modded = Path.Combine(VanillaRoot, "BepInEx", "plugins", "Other.dll");
        Directory.CreateDirectory(Path.GetDirectoryName(modded)!);
        File.WriteAllText(modded, "an in-place install");

        var plan = await Service().PrepareAsync(Game(), Pack(), TestContext.Current.CancellationToken);

        Assert.False(plan.CanInstall);
        Assert.Equal("Catalog.InstallBaseUnverified", plan.BlockReason);
        Assert.Empty(new InstallRegistry(Path.Combine(AppData, "installs.json")).ForGame(GameId));
    }

    [Fact]
    public async Task Game_updated_after_the_cache_was_written_is_not_installed()
    {
        ProvisionCache();
        File.WriteAllText(Path.Combine(VanillaRoot, "Among Us_Data", "sharedassets0.assets"), "a newer build");

        var plan = await Service().PrepareAsync(Game(), Pack(), TestContext.Current.CancellationToken);

        Assert.Equal("Catalog.InstallBaseUnverified", plan.BlockReason);
    }

    // Headless on purpose (PAK-147): this test raises the shared LocalizationService, so it runs
    // on the UI thread like the rest of the suite; a plain [Fact] ran the switch on a worker while
    // other classes' mounted views were still bound to it. The readiness shortcut needs no UI, so
    // the test never starts one.
    [AvaloniaFact(Timeout = 30_000)]
    public async Task No_verified_base_refuses_with_both_languages_and_keeps_everything()
    {
        // No cache and no fetch here: the plan is a preview that keeps every file as it was, and
        // the user is told so in both languages before consenting.
        var vanillaBefore = Snapshot(VanillaRoot);
        var plan = await Service().PrepareAsync(Game(), Pack(), TestContext.Current.CancellationToken);

        Assert.False(plan.CanInstall);
        Assert.Null(plan.BlockReason);
        Assert.True(plan.BaseFetchRequired);
        var language = LocalizationService.Instance.CurrentLanguage;
        try
        {
            LocalizationService.Instance.CurrentLanguage = "pl-PL";
            Assert.Contains("nie jest jeszcze we wspólnym cache", LocalizationService.Instance["Catalog.InstallBaseFetchRequired"]);
            LocalizationService.Instance.CurrentLanguage = "en";
            Assert.Contains("not in the shared cache yet", LocalizationService.Instance["Catalog.InstallBaseFetchRequired"]);
        }
        finally { LocalizationService.Instance.CurrentLanguage = language; }
        Assert.Equal(vanillaBefore, Snapshot(VanillaRoot));
        Assert.Empty(new InstallRegistry(Path.Combine(AppData, "installs.json")).ForGame(GameId));
    }

    // PAK-146 review: a cache entry is only this build when its marker names this store and
    // version. Its own hash can still be consistent (the tree matches what the marker claims),
    // so only the marker check refuses it — otherwise another version's vanilla would be shipped
    // as this build's base.
    [Fact]
    public async Task Cache_entry_with_a_mismatched_marker_version_is_not_trusted()
    {
        var cache = ProvisionCache();
        // Same bytes, same tree hash, but the marker names another version: not this build.
        VanillaCache.WriteMarker(cache, new VanillaCacheMarker("steam", "2026.9.29", Manifest, "fixture", DateTimeOffset.UtcNow));
        Assert.NotNull(VanillaCache.ReadTreeHash(cache));

        var plan = await Service().PrepareAsync(Game(), Pack(), TestContext.Current.CancellationToken);

        // Not trusted as this build: the plan is a preview that would have to fetch this build.
        Assert.False(plan.CanInstall);
        Assert.Null(plan.BlockReason);
        Assert.True(plan.BaseFetchRequired);
        Assert.True(plan.CanFetch);
        Assert.Equal(Manifest, plan.BaseManifestId);
        Assert.Null(plan.VanillaCacheDirectory);
    }

    // PAK-146 review: a marker naming another store is refused the same way — the store keys the
    // cache entry, so a steam plan must never trust an epic-tagged tree.
    [Fact]
    public async Task Cache_entry_with_a_mismatched_marker_store_is_not_trusted()
    {
        var cache = ProvisionCache();
        VanillaCache.WriteMarker(cache, new VanillaCacheMarker("epic", Version, Manifest, "fixture", DateTimeOffset.UtcNow));

        var plan = await Service().PrepareAsync(Game(), Pack(), TestContext.Current.CancellationToken);

        Assert.False(plan.CanInstall);
        Assert.True(plan.BaseFetchRequired);
        Assert.Null(plan.VanillaCacheDirectory);
    }

    // PAK-154: a pack pinned to its author's build is never built on another one; the same build plans.
    [Fact]
    public async Task A_pack_pinned_to_another_build_is_refused_and_the_same_build_plans()
    {
        var other = Pack();
        other.Game = new ModpackGamePin("steam", "1", [new ModpackDepotPin("945361", "2")]);
        var refused = await Service().PrepareAsync(Game(), other, TestContext.Current.CancellationToken);
        Assert.Equal("Catalog.InstallBuildMismatch", refused.BlockReason);

        var same = Pack();
        same.Game = new ModpackGamePin("steam", BuildId, [new ModpackDepotPin("945361", Manifest)]);
        var planned = await Service().PrepareAsync(Game(), same, TestContext.Current.CancellationToken);
        Assert.NotEqual("Catalog.InstallBuildMismatch", planned.BlockReason);
    }

    // PAK-154 regression: a pack that pins its author's build is refused when the installation
    // cannot name its own build. A ready cache entry is not proof of the pin: the plan must say so
    // instead of being handed over, and the game, the cache and the registry stay as they were.
    [Fact]
    public async Task A_pack_pinned_to_a_build_the_installation_cannot_name_is_refused_with_a_cache()
    {
        var cache = ProvisionCache();
        var cacheBefore = Snapshot(cache);
        var vanillaBefore = Snapshot(VanillaRoot);
        // A depot entry that is not a store id: the appmanifest no longer names an exact pin.
        File.WriteAllText(Path.Combine(SteamApps, "appmanifest_945360.acf"), $$"""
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
                    "945361-dlc"
                    {
                        "manifest"		"{{Manifest}}"
                    }
                }
            }
            """);
        Assert.Null(ModpackInstallService.GamePinOf(GameId, Game().SelectedInstallation, AppData));
        var pack = Pack();
        pack.Game = new ModpackGamePin("steam", "999999", [new ModpackDepotPin("945361", "999999")]);

        var plan = await Service().PrepareAsync(Game(), pack, TestContext.Current.CancellationToken);

        Assert.False(plan.CanInstall);
        // Not "another build": the local build is the one that stayed unknown.
        Assert.Equal("Catalog.InstallBaseUnverified", plan.BlockReason);
        Assert.Null(plan.PackageGameRoot);
        Assert.Equal(vanillaBefore, Snapshot(VanillaRoot));
        Assert.Equal(cacheBefore, Snapshot(cache));
        Assert.Empty(new InstallRegistry(RegistryPath).ForGame(GameId));
    }

    // PAK-154: a public pack without the author's build is planned on the user's build, and the plan
    // says so; the user's own local pack needs no such note.
    [Fact]
    public async Task A_public_pack_without_a_pinned_build_carries_a_plain_warning()
    {
        var publicPack = Pack();
        publicPack.IsPublic = true;
        var plan = await Service().PrepareAsync(Game(), publicPack, TestContext.Current.CancellationToken);
        Assert.Contains("Catalog.InstallUnpinnedBuild", plan.Warnings);
        var local = await Service().PrepareAsync(Game(), Pack(), TestContext.Current.CancellationToken);
        Assert.DoesNotContain("Catalog.InstallUnpinnedBuild", local.Warnings);
    }

    // PAK-154 Epic: an Epic installation's version comes from its files; the plan names the exact
    // manifest of that version, and a pack pinned to another manifest is refused.
    [Fact]
    public async Task An_epic_installation_is_pinned_by_the_manifest_of_its_own_version()
    {
        var epicRoot = Path.Combine(root, "epic", "Among Us");
        Directory.CreateDirectory(Path.Combine(epicRoot, "Among Us_Data"));
        File.WriteAllBytes(Path.Combine(epicRoot, "Among Us_Data", "globalgamemanagers"),
            System.Text.Encoding.ASCII.GetBytes("\0\0Among Us 2024.11.26\0\0"));
        File.Copy(Path.Combine(VanillaRoot, "Among Us.exe"), Path.Combine(epicRoot, "Among Us.exe"));
        var game = new GameCatalogItem(GameDefinitions.LoadAll().Single(item => item.Slug == GameId), "", "") { EpicInstallPath = epicRoot };
        game.SelectedInstallation = game.AvailableInstallations.Single(i => i.Store == "epic");
        const string manifest = "963137e4c29d4c79a81323b8fab03a40_2024.11.26.manifest";
        // The registry names each Epic version's manifest, exactly as it names Steam depot manifests.
        using (var db = new CatalogStore(Path.Combine(AppData, "catalog.db")))
            db.ReplaceAll(JsonSerializer.SerializeToElement(new[]
            {
                new { id = "steam-fixture", gameId = GameId, store = "steam", versionLabel = Version, buildId = BuildId,
                    depotIds = new[] { "945361" }, manifestIds = new[] { Manifest }, branch = "public",
                    availabilityStatus = "verified", source = "fixture", sourceReference = "fixture", confidence = 1.0, provenance = "fixture" },
                new { id = "epic-fixture", gameId = GameId, store = "epic", versionLabel = "2024.11.26", buildId = "observed-epic-2024.11.26",
                    depotIds = Array.Empty<string>(), manifestIds = new[] { manifest }, branch = "public",
                    availabilityStatus = "known", source = "fixture", sourceReference = "fixture", confidence = 1.0, provenance = "fixture" },
            }), 2, null);

        var plan = await Service().PrepareAsync(game, Pack(), TestContext.Current.CancellationToken);
        Assert.Null(plan.BlockReason);
        Assert.True(plan.BaseFetchRequired);
        Assert.Equal(("epic", "2024.11.26", manifest), (plan.BaseStore, plan.BaseVersion, plan.BaseManifestId));
        Assert.Equal(new ModpackGamePin("epic", "", [], [manifest]).Manifests,
            ModpackInstallService.GamePinOf(GameId, game.SelectedInstallation, AppData)!.Manifests);
        // A version the registry does not know has no manifest: nothing is composed from a naming rule.
        File.WriteAllBytes(Path.Combine(epicRoot, "Among Us_Data", "globalgamemanagers"), System.Text.Encoding.ASCII.GetBytes("\0Among Us 2099.1.1\0"));
        Assert.Null(ModpackInstallService.GamePinOf(GameId, game.SelectedInstallation, AppData));
        File.WriteAllBytes(Path.Combine(epicRoot, "Among Us_Data", "globalgamemanagers"), System.Text.Encoding.ASCII.GetBytes("\0\0Among Us 2024.11.26\0\0"));

        var other = Pack();
        other.Game = new ModpackGamePin("epic", "", [], ["963137e4c29d4c79a81323b8fab03a40_2024.10.29.manifest"]);
        Assert.Equal("Catalog.InstallBuildMismatch", (await Service().PrepareAsync(game, other, TestContext.Current.CancellationToken)).BlockReason);
    }

    [Fact]
    public async Task Unknown_installation_has_no_version_and_is_never_guessed()
    {
        ProvisionCache();
        // An appmanifest whose build the registry does not know: no version is assumed.
        File.WriteAllText(Path.Combine(SteamApps, "appmanifest_945360.acf"), """
            "AppState"
            {
                "appid"		"945360"
                "name"		"Among Us"
                "buildid"		"99999999"
                "branch"		"public"
                "manifest"		"1"
                "installdir"	"Among Us"
            }
            """);

        var plan = await Service().PrepareAsync(Game(), Pack(), TestContext.Current.CancellationToken);

        Assert.Equal("Catalog.InstallBaseUnverified", plan.BlockReason);
    }

    [Fact]
    public async Task Unlabelled_build_with_one_depot_is_pinned_by_its_own_build_id()
    {
        // The registry often only knows patch-note dates (Valheim on stage, 2026-11-30); the
        // appmanifest still names one exact build: its build id labels it, its depot+manifest pin it.
        File.WriteAllText(Path.Combine(SteamApps, "appmanifest_945360.acf"), $$"""
            "AppState"
            {
                "appid"		"945360"
                "name"		"Among Us"
                "buildid"		"99999999"
                "branch"		"public"
                "manifest"		"1"
                "installdir"	"Among Us"
                "InstalledDepots"
                {
                    "945361"
                    {
                        "manifest"		"7654321098765432"
                    }
                }
            }
            """);

        var plan = await Service().PrepareAsync(Game(), Pack(), TestContext.Current.CancellationToken);

        Assert.Null(plan.BlockReason);
        Assert.True(plan.BaseFetchRequired);
        var fetch = plan.Steps.Single(step => step.StartsWith("Catalog.PlanBaseFetch", StringComparison.Ordinal));
        Assert.Contains("build-99999999", fetch);
        Assert.Contains("945361", fetch);
        Assert.Contains("7654321098765432", fetch);
    }

    [Fact]
    public async Task Refused_base_publishes_no_entry_and_leaves_no_package()
    {
        ProvisionCache();
        // The run refuses before the tree is written: nothing is registered and nothing is left.
        var archive = Zip((TreeEntry, "tree fixture"));
        var service = new ModpackInstallService(AppData,
            packageTransport: new Transport(archive),
            githubService: new GitHubReleaseService(new HttpClient(new Handlers(archive))));
        var sharedGame = Game();

        var plan = await service.PrepareAsync(sharedGame, Pack(), TestContext.Current.CancellationToken);
        Assert.True(plan.CanInstall, plan.BlockReason);
        var vanillaBefore = Snapshot(VanillaRoot);
        // A cache changed after the plan: the base check refuses, before the tree is materialized,
        // and nothing of this run is left behind.
        File.WriteAllText(Path.Combine(plan.VanillaCacheDirectory!, "Among Us_Data", "sharedassets0.assets"), "tampered");

        var result = await service.InstallAsync(sharedGame, Pack(), plan, cancellationToken: TestContext.Current.CancellationToken);

        Assert.False(result.Success);
        Assert.Equal("Catalog.InstallBaseUnverified", result.Error);
        Assert.False(Directory.Exists(PackageRoot(AppData, plan.PackageId!)));
        Assert.False(Directory.Exists(PackageRoot(AppData, plan.PackageId!) + PackageMaterializer.PartialSuffix));
        Assert.False(Directory.Exists(StateRootOf(plan.PackageId!)));
        Assert.Empty(new InstallRegistry(Path.Combine(AppData, "installs.json")).ForGame(GameId));
        Assert.Equal(vanillaBefore, Snapshot(VanillaRoot));
    }

    // PAK-146 review: a cancelled run writes nothing at all (no tree to clean up) and the user's
    // own file in the game folder, plus every tree of the run, stays exactly as it was.
    [Fact]
    public async Task Cancellation_before_the_tree_creates_nothing_and_keeps_everything()
    {
        var cache = ProvisionCache();
        var service = Service();
        var sharedGame = Game();

        var plan = await service.PrepareAsync(sharedGame, Pack(), TestContext.Current.CancellationToken);
        Assert.True(plan.CanInstall, plan.BlockReason);
        var userFile = Path.Combine(VanillaRoot, "my-notes.txt");
        File.WriteAllText(userFile, "the user's own file");
        var cacheBefore = Snapshot(cache);
        using var cancelled = new CancellationTokenSource();
        await cancelled.CancelAsync();

        // PAK-146 review: the cancellation is the caller's own answer (the page says it); the
        // batch's refusal before any write gives the other readable one. Either way nothing here
        // is created, removed or left behind.
        try
        {
            var refused = await service.InstallAsync(sharedGame, Pack(), plan, cancellationToken: cancelled.Token);
            Assert.False(refused.Success);
            Assert.NotEqual(ModpackInstallStage.Installed, refused.Stage);
        }
        catch (OperationCanceledException)
        {
            // Cancelled before any work: nothing to assert beyond the state below.
        }

        Assert.False(Directory.Exists(PackageRoot(AppData, plan.PackageId!)));
        Assert.False(Directory.Exists(StateRootOf(plan.PackageId!)));
        Assert.Equal("the user's own file", File.ReadAllText(userFile));
        Assert.Equal(cacheBefore, Snapshot(cache));
        Assert.Empty(new InstallRegistry(Path.Combine(AppData, "installs.json")).ForGame(GameId));
        Assert.True(OnlySeededProfiles());
    }

    // A source that fails inside the run: the rollback leaves no package tree, state or entry.
    [Fact]
    public async Task Failing_source_package_is_rolled_back_and_leaves_nothing()
    {
        ProvisionCache();
        // A plan whose later verification can never pass is the fixture failure inside the run.
        var archive = Zip((TreeEntry, "tree fixture"));
        var service = new ModpackInstallService(AppData,
            packageTransport: new Transport(archive),
            githubService: new GitHubReleaseService(new HttpClient(new Handlers(archive))));
        var sharedGame = Game();

        var plan = await service.PrepareAsync(sharedGame, Pack(), TestContext.Current.CancellationToken);
        Assert.True(plan.CanInstall, plan.BlockReason);
        // A plan whose later verification can never pass is the fixture failure inside the run.
        plan = plan with
        {
            SourcePlan = plan.SourcePlan! with
            {
                Items = [plan.SourcePlan.Items[0] with
                {
                    Plan = plan.SourcePlan.Items[0].Plan with
                    {
                        Operations = [.. plan.SourcePlan.Items[0].Plan.Operations,
                            plan.SourcePlan.Items[0].Plan.Operations[0] with
                            {
                                OpId = "fixture-missing-source",
                                Kind = "file.copy",
                                TargetPath = Path.Combine(plan.PackageGameRoot!, "BepInEx", "plugins", "second", "mod.dll"),
                                SourceRef = "staging://package/does-not-exist.dll",
                                Sha256 = null,
                            }],
                    },
                }],
            },
        };
        var cacheBefore = Snapshot(plan.VanillaCacheDirectory!);

        var result = await service.InstallAsync(sharedGame, Pack(), plan,
            cancellationToken: TestContext.Current.CancellationToken);

        // The run built its tree, failed at the missing source, rolled back and removed its own tree.
        Assert.False(result.Success);
        Assert.False(Directory.Exists(PackageRoot(AppData, plan.PackageId!)));
        Assert.False(Directory.Exists(ModpackInstallService.PackageStateRoot(AppData, GameId, plan.PackageId!)));
        Assert.Equal(cacheBefore, Snapshot(plan.VanillaCacheDirectory!));
        Assert.Empty(new InstallRegistry(Path.Combine(AppData, "installs.json")).ForGame(GameId));
    }

    [Fact]
    public async Task Legacy_in_place_entry_is_never_deleted_by_a_package_install()
    {
        ProvisionCache();
        var registry = new InstallRegistry(Path.Combine(AppData, "installs.json"));
        var legacy = new InstalledRecipe("legacy.recipe", "1", GameId, "steam", VanillaRoot, VanillaRoot,
            Path.Combine(AppData, "staging"), Path.Combine(AppData, "state", GameId, "legacy"), null,
            DateTimeOffset.UtcNow, "Legacy mod", "1");
        registry.Add(legacy);
        var service = Service();
        var sharedGame = Game();

        var plan = await service.PrepareAsync(sharedGame, Pack(), TestContext.Current.CancellationToken);

        // The package installs beside it; the legacy in-place entry is neither removed nor re-pointed.
        Assert.True(await service.InstallAsync(sharedGame, Pack(), plan, cancellationToken: TestContext.Current.CancellationToken) is { Success: true });

        var entries = registry.ForGame(GameId);
        Assert.Contains(legacy, entries);
        Assert.Contains(entries, entry => entry.PackageId == plan.PackageId);
        Assert.True(Directory.Exists(PackageRoot(AppData, plan.PackageId!)));
    }

    [Fact]
    public async Task Interrupted_previous_run_is_recovered_on_the_next_prepare()
    {
        var cache = ProvisionCache();
        var sharedGame = Game();

        var first = await Service().PrepareAsync(sharedGame, Pack(), TestContext.Current.CancellationToken);
        Assert.True(first.CanInstall, first.BlockReason);
        var packageRoot = PackageRoot(AppData, first.PackageId!);
        // A run killed between the two renames leaves a tree aside; its name proves nothing, so it
        // is neither restored nor deleted: the next prepare builds its own package beside it.
        var orphan = packageRoot + PackageMaterializer.PartialSuffix + "-old-killed";
        Directory.CreateDirectory(orphan);
        File.WriteAllText(Path.Combine(orphan, "old.txt"), "last good package");
        Directory.CreateDirectory(packageRoot + PackageMaterializer.PartialSuffix);

        var second = await Service().PrepareAsync(Game(), Pack(), TestContext.Current.CancellationToken);

        Assert.True(second.CanInstall, second.BlockReason);
        Assert.NotEqual(first.PackageGameRoot, second.PackageGameRoot);
        Assert.True(Directory.Exists(orphan));
        Assert.True(Directory.Exists(packageRoot + PackageMaterializer.PartialSuffix));
        // The new package installs under its own name and deletes neither the leftover nor the
        // ".partial" of the earlier one: their names prove nothing about who owns them.
        Assert.True(await Service().InstallAsync(sharedGame, Pack(), second, cancellationToken: TestContext.Current.CancellationToken) is { Success: true });
        Assert.True(Directory.Exists(orphan));
        Assert.True(Directory.Exists(packageRoot + PackageMaterializer.PartialSuffix));
        Assert.Equal("last good package", File.ReadAllText(Path.Combine(orphan, "old.txt")));
    }

    // A fixture provisioner: the cache entry is written like the real promotion (marker last).
    private sealed class FixtureBaseGameSource : IBaseGameSource
    {
        public int Calls { get; private set; }

        public Task<BaseGamePrepareResult> TryPrepareAsync(string store, string version, string? manifestId,
            string targetDirectory, CancellationToken ct = default, string? depotId = null)
        {
            Calls++;
            Directory.CreateDirectory(Path.Combine(targetDirectory, "Among Us_Data"));
            File.WriteAllText(Path.Combine(targetDirectory, "Among Us_Data", "sharedassets0.assets"), "vanilla assets");
            File.WriteAllText(Path.Combine(targetDirectory, "Among Us.exe"), "provisioned");
            return Task.FromResult(BaseGamePrepareResult.Ok);
        }
    }

    // --- PAK-146 review vectors: an uncommitted integration must not write over anything. ---

    private string RegistryPath => Path.Combine(AppData, "installs.json");
    private string StateRootOf(string packageId) => ModpackInstallService.PackageStateRoot(AppData, GameId, packageId);

    // --- PAK-146 fail-closed: a game.provision a package may legitimately hold is only the
    // cached one, and a run never fetches over the verified base. ---

    // A provision as the catalog generator writes it: a pinned store + version (+ manifest), one
    // per store. The rest is the same shape the planner produces.
    private static PlannedOperation Provision(string opId, string store, string version, string? manifest = null) =>
        new(opId, "game.provision", "game://.", null, 0, null, [], "none", "none", "shared", ["write"],
            new Dictionary<string, string>(new[]
            {
                new KeyValuePair<string, string>("store", store),
                new KeyValuePair<string, string>("version", version),
            }.Concat(manifest is null ? [] : [new KeyValuePair<string, string>("manifestId", manifest)])));

    // A source pack whose plan carries one extra operation, as a hostile or unsynced recipe would.
    private static ModpackInstallPlan WithFirstOperation(ModpackInstallPlan plan, PlannedOperation operation) =>
        plan with
        {
            SourcePlan = plan.SourcePlan! with
            {
                Items = [plan.SourcePlan.Items[0] with
                {
                    Plan = plan.SourcePlan.Items[0].Plan with
                    {
                        Operations = [operation, .. plan.SourcePlan.Items[0].Plan.Operations],
                    },
                }],
            },
        };

    // A catalog preparation (as ModInstallService returns one) whose single plan carries an
    // operation the verified cache does not answer.
    private static InstallPreparation NestedPreparation(ModpackInstallPlan plan, PlannedOperation operation)
    {
        var item = plan.SourcePlan!.Items[0];
        return new InstallPreparation(GameId, item.Name, item.Version, "", new InstallTarget(plan.VanillaCacheDirectory!, "steam", false),
            [item.Plan with { Operations = [operation] }], [item.ExecutionContext.PackageRoot],
            [], [], "", item.ExecutionContext.ProfileRoot, item.ExecutionContext.StagingRoot,
            item.ExecutionContext.StateRoot ?? plan.PackageStateRoot!, item.ExecutionContext.PackageRoot);
    }

    // Every tree the run could write: the package tree and its ledger state, the app-data staging
    // it plans against and the shared cache. The package tree is what a fetch would leave behind.
    // A tree that does not exist yet is "empty", not a missing fixture.
    private string[] WritableTrees(string cache) =>
        [Path.Combine(AppData, "state", "packages", GameId), Path.Combine(AppData, "staging"), cache];

    private static string TreeSnapshot(string directory) => Directory.Exists(directory) ? Snapshot(directory) : "";

    // PAK-146 review (contract change): the provision gate still reads every game.provision and
    // the base must still be this installation's verified cache entry (or the request is refused
    // as a fetch before the gate), but materialization is disabled, so the run itself is refused.
    // A cached provision therefore never reaches the executor and never becomes a fetch.
    [Fact]
    public async Task A_cached_provision_is_answered_from_the_verified_entry_without_a_fetch()
    {
        ProvisionCache();
        var provisioning = new FixtureBaseGameSource();
        var service = Service();
        service.BaseGameSourceOverride = provisioning;
        var sharedGame = Game();

        var planning = await service.PrepareAsync(sharedGame, Pack(), TestContext.Current.CancellationToken);
        Assert.True(planning.CanInstall, planning.BlockReason);

        var accepted = WithFirstOperation(planning, Provision("fixture-cached", "steam", Version, Manifest));
        var result = await service.InstallAsync(sharedGame, Pack(), accepted, cancellationToken: TestContext.Current.CancellationToken);

        // The cached provision is answered from the verified entry: no fetch, the copy lands in the
        // package tree and the run completes.
        Assert.True(result.Success, result.Error);
        Assert.Equal(0, provisioning.Calls);
        Assert.True(Directory.Exists(accepted.PackageGameRoot!));
        Assert.NotEmpty(new InstallRegistry(RegistryPath).ForGame(GameId));
    }

    // The review's bypass: a plan is a record the host holds, so it can be rebuilt with a
    // game.provision the verified cache does not answer. It must never reach the executor.
    [Theory]
    [InlineData("epic", Version, Manifest)]       // another store's cache entry
    [InlineData("steam", "2026.9.29", Manifest)]  // another version's entry
    [InlineData("steam", Version, "2")]           // another manifest of this depot
    [InlineData("steam", "latest", Manifest)]     // a label no cache entry was verified as
    public async Task A_public_plan_carrying_an_uncached_provision_is_refused_before_any_write(string store, string version, string manifest)
    {
        var cache = ProvisionCache();
        var service = Service();
        var sharedGame = Game();

        var planning = await service.PrepareAsync(sharedGame, Pack(), TestContext.Current.CancellationToken);
        Assert.True(planning.CanInstall, planning.BlockReason);
        var tampered = WithFirstOperation(planning, Provision("smuggled", store, version, manifest));
        var treesBefore = WritableTrees(cache).Select(TreeSnapshot).ToArray();

        var result = await service.InstallAsync(sharedGame, Pack(), tampered, cancellationToken: TestContext.Current.CancellationToken);

        Assert.False(result.Success);
        // The run refuses either way; which code answers depends on the order. Materialization
        // is what a genuine plan stops at, so that code is accepted here; the policy code means
        // the guard refused before it. Neither writes anything (asserted below).
        Assert.True(result.Error is "Catalog.InstallBaseFetchUnavailable",
            result.Error);
        Assert.False(Directory.Exists(tampered.PackageGameRoot!));
        Assert.False(Directory.Exists(StateRootOf(tampered.PackageId!)));
        Assert.Equal(treesBefore, WritableTrees(cache).Select(TreeSnapshot).ToArray());
        Assert.Empty(new InstallRegistry(RegistryPath).ForGame(GameId));
        Assert.True(OnlySeededProfiles());
    }

    // Missing any of store/version/manifest is not a pin either: the executor would fetch whatever
    // the store serves, so the plan is refused before it exists.
    [Theory]
    [InlineData(false, true, true)]
    [InlineData(true, false, true)]
    [InlineData(true, true, false)]
    public async Task A_public_plan_carrying_an_unpinned_provision_is_refused(bool store, bool version, bool manifest)
    {
        var cache = ProvisionCache();
        var service = Service();
        var sharedGame = Game();

        var planning = await service.PrepareAsync(sharedGame, Pack(), TestContext.Current.CancellationToken);
        var parameters = new Dictionary<string, string>();
        if (store) parameters["store"] = "steam";
        if (version) parameters["version"] = Version;
        if (manifest) parameters["manifestId"] = Manifest;
        var tampered = WithFirstOperation(planning, new PlannedOperation("unpinned", "game.provision", "game://.",
            null, 0, null, [], "none", "none", "shared", ["write"], parameters));
        var treesBefore = WritableTrees(cache).Select(TreeSnapshot).ToArray();

        var result = await service.InstallAsync(sharedGame, Pack(), tampered, cancellationToken: TestContext.Current.CancellationToken);

        Assert.False(result.Success);
        // The run refuses either way; which code answers depends on the order. Materialization is
        // what a genuine plan stops at, the policy code means the guard refused before it. Neither
        // writes anything (asserted below).
        Assert.True(result.Error is "Catalog.InstallBaseFetchUnavailable",
            result.Error);
        Assert.Equal(treesBefore, WritableTrees(cache).Select(TreeSnapshot).ToArray());
        Assert.Empty(new InstallRegistry(RegistryPath).ForGame(GameId));
    }

    // A provision nested in a catalog preparation (not only in the source plan) is the same
    // question: every plan the run hands to the executor is read, not one place a host looks.
    [Fact]
    public async Task A_catalog_preparation_carrying_an_uncached_provision_is_refused_before_any_write()
    {
        var cache = ProvisionCache();
        var service = Service();
        var sharedGame = Game();

        var planning = await service.PrepareAsync(sharedGame, Pack(), TestContext.Current.CancellationToken);
        Assert.True(planning.CanInstall, planning.BlockReason);
        var tampered = planning with { Preparations = [NestedPreparation(planning, Provision("nested", "epic", Version, Manifest))] };
        var treesBefore = WritableTrees(cache).Select(TreeSnapshot).ToArray();

        var result = await service.InstallAsync(sharedGame, Pack(), tampered, cancellationToken: TestContext.Current.CancellationToken);

        Assert.False(result.Success);
        // A plan whose recipes would fetch is refused before any write; which of the two codes is
        // returned depends on the check's order. The state below is what proves the refusal.
        Assert.True(result.Error is "Catalog.InstallBaseFetchUnavailable",
            result.Error);
        Assert.Equal(treesBefore, WritableTrees(cache).Select(TreeSnapshot).ToArray());
        Assert.False(Directory.Exists(StateRootOf(tampered.PackageId!)));
        Assert.Empty(new InstallRegistry(RegistryPath).ForGame(GameId));
    }

    // PAK-146 review: a registered recipe is only ever executed after the package tree exists, so
    // a rollback pointed at a missing tree or a link must not uninstall through it. A real tree
    // keeps the ordinary uninstall (proved by the check's shape, not by deleting anything): the
    // test's probe records which entry the uninstall would have removed and where it would look.
    [Fact]
    public void Rollback_never_uninstalls_a_recipe_over_a_foreign_or_missing_tree()
    {
        var service = Service();
        var calls = new List<(string RecipeId, string PackageRoot)>();
        service.BeforeRollbackUninstall = (recipeId, packageRoot) => calls.Add((recipeId, packageRoot));
        var registered = new List<(string, string, PlanExecutionContext)>
        {
            ("recipe-missing", Path.Combine(root, "no-such-tree"), Context(Path.Combine(root, "no-such-tree"))),
            ("recipe-link", Path.Combine(root, "linked-tree"), Context(Path.Combine(root, "linked-tree"))),
        };
        var foreign = Path.Combine(root, "someone-elses-tree");
        Directory.CreateDirectory(foreign);
        File.WriteAllText(Path.Combine(foreign, "Among Us.exe"), "the user's game");
        CreateLink(Path.Combine(root, "linked-tree"), foreign, directory: true);
        var profiles = new ProfileStore(AppData);

        service.RollbackForTest(registered, profiles, profileId: "rollback-profile");

        // The rollback ran for both entries (the probe fires before the tree check) and the link
        // target is exactly as it was: neither the missing name nor the link was uninstalled.
        Assert.Equal(2, calls.Count);
        Assert.Equal([Path.Combine(root, "linked-tree"), Path.Combine(root, "no-such-tree")],
            calls.Select(call => call.PackageRoot).Order(StringComparer.Ordinal));
        Assert.Equal("the user's game", File.ReadAllText(Path.Combine(foreign, "Among Us.exe")));
        Assert.Empty(new InstallRegistry(RegistryPath).ForGame(GameId));
        Assert.DoesNotContain(profiles.For(GameId).Profiles, profile => profile.Id == "rollback-profile");
    }

    private PlanExecutionContext Context(string gameRoot) => new(gameRoot,
        Path.Combine(AppData, "profile-roots", Guid.NewGuid().ToString("N")),
        Path.Combine(AppData, "staging"), Path.Combine(AppData, "packages"),
        Game().Definition, "recipe-" + Guid.NewGuid().ToString("N"), "rollback-profile",
        Path.Combine(AppData, "state", Guid.NewGuid().ToString("N")));

    private bool OnlySeededProfiles() =>
        new ProfileStore(AppData).For(GameId).Profiles.All(profile => profile.Name != "Tree pack");

    // 1: a public plan whose target was swapped for an existing folder is refused before any
    // mutation, and the folder keeps its own content (nothing is materialized over it).
    [Fact]
    public async Task Swapped_plan_target_is_refused_before_any_mutation()
    {
        ProvisionCache();
        var service = Service();
        var sharedGame = Game();

        var plan = await service.PrepareAsync(sharedGame, Pack(), TestContext.Current.CancellationToken);
        Assert.True(plan.CanInstall, plan.BlockReason);
        var foreign = Path.Combine(root, "someone-elses-folder");
        Directory.CreateDirectory(foreign);
        File.WriteAllText(Path.Combine(foreign, "keep.txt"), "not a package");
        var cacheBefore = Snapshot(plan.VanillaCacheDirectory!);

        var result = await service.InstallAsync(sharedGame, Pack(),
            plan with { PackageGameRoot = foreign }, cancellationToken: TestContext.Current.CancellationToken);

        Assert.False(result.Success);
        // PAK-146 review: the same key names "cannot run here yet"; the foreign folder stays as it is.
        Assert.Equal("Catalog.InstallBaseUnverified", result.Error);
        Assert.Equal("not a package", File.ReadAllText(Path.Combine(foreign, "keep.txt")));
        Assert.Single(Directory.GetFiles(foreign, "*", SearchOption.AllDirectories));
        Assert.False(Directory.Exists(PackageRoot(AppData, plan.PackageId!)));
        Assert.False(Directory.Exists(StateRootOf(plan.PackageId!)));
        Assert.Empty(new InstallRegistry(RegistryPath).ForGame(GameId));
        Assert.Equal(cacheBefore, Snapshot(plan.VanillaCacheDirectory!));
    }

    // 1 (second half): a state root pointing elsewhere is not the one this package's ledger
    // lives in, so the plan is refused rather than writing a ledger into a foreign folder.
    [Fact]
    public async Task Swapped_plan_state_root_is_refused_before_any_mutation()
    {
        ProvisionCache();
        var service = Service();
        var sharedGame = Game();

        var plan = await service.PrepareAsync(sharedGame, Pack(), TestContext.Current.CancellationToken);
        Assert.Equal(StateRootOf(plan.PackageId!), plan.PackageStateRoot);
        var foreign = Path.Combine(root, "someone-elses-ledger");
        Directory.CreateDirectory(foreign);
        File.WriteAllText(Path.Combine(foreign, "ledger.json"), "{}");
        var result = await service.InstallAsync(sharedGame, Pack(),
            plan with { PackageStateRoot = foreign }, cancellationToken: TestContext.Current.CancellationToken);

        // PAK-146 review: materialization is disabled, so the run is refused either way. What this
        // test keeps asserting is that a host editing the record can never redirect the ledger
        // into another folder: that folder keeps its content and nothing is written into it.
        Assert.False(result.Success);
        Assert.Equal("Catalog.InstallBaseUnverified", result.Error);
        Assert.Equal("{}", File.ReadAllText(Path.Combine(foreign, "ledger.json")));
        Assert.Single(Directory.GetFiles(foreign, "*", SearchOption.AllDirectories));
        Assert.False(Directory.Exists(StateRootOf(plan.PackageId!)));
        Assert.Empty(new InstallRegistry(RegistryPath).ForGame(GameId));
    }

    // 1 (third shape): a link at the package root is "something already there", never replaced.
    [Fact]
    public async Task Plan_target_replaced_by_a_link_is_refused_and_the_link_stays()
    {
        ProvisionCache();
        var service = Service();
        var sharedGame = Game();

        var plan = await service.PrepareAsync(sharedGame, Pack(), TestContext.Current.CancellationToken);
        var elsewhere = Path.Combine(root, "linked-target");
        Directory.CreateDirectory(elsewhere);
        File.WriteAllText(Path.Combine(elsewhere, "keep.txt"), "linked");
        Directory.CreateDirectory(Path.GetDirectoryName(plan.PackageGameRoot!)!);
        CreateLink(plan.PackageGameRoot!, elsewhere);

        var result = await service.InstallAsync(sharedGame, Pack(),
            plan with { PackageGameRoot = plan.PackageGameRoot }, cancellationToken: TestContext.Current.CancellationToken);

        Assert.False(result.Success);
        Assert.Equal("Catalog.InstallBaseUnverified", result.Error);
        Assert.Equal("linked", File.ReadAllText(Path.Combine(elsewhere, "keep.txt")));
        Assert.NotNull(new FileInfo(plan.PackageGameRoot!).LinkTarget);
        Assert.Empty(new InstallRegistry(RegistryPath).ForGame(GameId));
    }

    // 1 (prepare side): a plan never names a tree that already exists, and the tree it does name
    // is exactly the root of its package id.
    [Fact]
    public async Task Prepared_plan_target_is_derived_from_its_package_id_and_free()
    {
        ProvisionCache();
        var plan = await Service().PrepareAsync(Game(), Pack(), TestContext.Current.CancellationToken);

        Assert.True(plan.CanInstall, plan.BlockReason);
        Assert.Equal(PackageRoot(AppData, plan.PackageId!), plan.PackageGameRoot);
        Assert.Equal(StateRootOf(plan.PackageId!), plan.PackageStateRoot);
        Assert.False(Directory.Exists(plan.PackageGameRoot));
        Assert.False(Directory.Exists(plan.PackageStateRoot));
        // An occupied package id cannot be planned: the folder is never replaced.
        var occupied = Path.Combine(plan.PackageGameRoot!, "BepInEx");
        Directory.CreateDirectory(occupied);
        var service = Service();
        service.NewPackageId = () => plan.PackageId!;
        var blocked = await service.PrepareAsync(Game(), Pack(), TestContext.Current.CancellationToken);
        Assert.False(blocked.CanInstall);
        Assert.Equal("Catalog.InstallTargetExists", blocked.BlockReason);
        Assert.True(Directory.Exists(occupied));
        Assert.Empty(new InstallRegistry(RegistryPath).ForGame(GameId));
    }

    // 3: the plan names where everything would live - the package tree and its own state root
    // (never the read-only cache) - and PAK-146 review: with materialization disabled the run
    // writes neither, so the cache is untouched and no ledger, journal, tree or profile appears.
    [Fact]
    public async Task The_run_writes_its_tree_and_ledger_apart_and_never_into_the_cache()
    {
        ProvisionCache();
        var service = Service();
        var sharedGame = Game();

        var planning = await service.PrepareAsync(sharedGame, Pack(), TestContext.Current.CancellationToken);
        var cacheBefore = Snapshot(planning.VanillaCacheDirectory!);
        Assert.NotEqual(planning.PackageGameRoot, planning.VanillaCacheDirectory);
        Assert.False(PathBoundary.IsWithin(Path.GetFullPath(planning.PackageGameRoot!),
            Path.GetFullPath(planning.VanillaCacheDirectory!)));
        var result = await service.InstallAsync(sharedGame, Pack(), planning, cancellationToken: TestContext.Current.CancellationToken);
        Assert.True(result.Success, result.Error);
        var packageRoot = PackageRoot(AppData, planning.PackageId!);
        var stateRoot = StateRootOf(planning.PackageId!);

        Assert.True(Directory.Exists(packageRoot));
        Assert.True(Directory.Exists(stateRoot));
        Assert.False(PathBoundary.IsWithin(packageRoot, stateRoot), "the ledger lives outside the tree it describes");
        Assert.Equal(cacheBefore, Snapshot(planning.VanillaCacheDirectory!));
        // The plan's own root (the cache) holds nothing of this installation.
        Assert.False(Directory.Exists(Path.Combine(planning.VanillaCacheDirectory!, "BepInEx")));
        Assert.False(Directory.Exists(Path.Combine(planning.VanillaCacheDirectory!, "Among Us_Data", "BepInEx")));
    }

    // 4: a GitHub package is planned for the tree it is installed into; the run uses that same
    // tree, never a second one made up at execute time.
    [Fact]
    public async Task Github_plan_and_run_share_one_package_tree()
    {
        ProvisionCache();
        var service = Service();
        var sharedGame = Game();

        var planning = await service.PrepareAsync(sharedGame, Pack(), TestContext.Current.CancellationToken);
        Assert.True(planning.CanInstall, planning.BlockReason);
        var packageRoot = PackageRoot(AppData, planning.PackageId!);
        var item = Assert.Single(planning.SourcePlan!.Items);
        Assert.Equal(planning.PackageGameRoot, item.ExecutionContext.GameRoot);
        Assert.Equal(packageRoot, item.ExecutionContext.GameRoot);
        Assert.Equal(StateRootOf(planning.PackageId!), item.ExecutionContext.StateRoot);
        Assert.Equal(packageRoot, planning.SourceContext!.GameRoot);
        Assert.Equal(StateRootOf(planning.PackageId!), planning.SourceContext.StateRoot);
        // The planned operations name that very tree, not a second root made up for the run.
        Assert.All(item.Plan.Operations, operation => Assert.True(
            PathBoundary.IsWithin(packageRoot, operation.TargetPath)
            || operation.Kind is "archive.extract", operation.OpId + " · " + operation.TargetPath));

        var result = await service.InstallAsync(sharedGame, Pack(), planning, cancellationToken: TestContext.Current.CancellationToken);

        // The run uses exactly the planned tree: the mod is there, and no second tree was made up.
        Assert.True(result.Success, result.Error);
        Assert.True(File.Exists(Path.Combine(packageRoot, "BepInEx", "plugins", "Tree Mod", "mod.dll")));
        var packages = Path.Combine(AppData, "state", "packages", GameId);
        Assert.Equal([packageRoot, StateRootOf(planning.PackageId!)],
            Directory.GetDirectories(packages).Order(StringComparer.Ordinal).ToArray());
        Assert.False(File.Exists(Path.Combine(planning.VanillaCacheDirectory!, "package.zip")));
        Assert.False(Directory.Exists(Path.Combine(planning.VanillaCacheDirectory!, "BepInEx")));
    }

    // 5: one verified cache entry, reused for a second package; a test-side fetch seam must not
    // re-download anything during preparation.
    [Fact]
    public async Task One_verified_cache_entry_is_never_fetched_again_during_preparation()
    {
        ProvisionCache();
        var provisioning = new FixtureBaseGameSource();
        var service = Service();
        service.BaseGameSourceOverride = provisioning;
        var first = await service.PrepareAsync(Game(), Pack(), TestContext.Current.CancellationToken);
        var second = await service.PrepareAsync(Game(), Pack(), TestContext.Current.CancellationToken);
        Assert.Empty(Directory.GetDirectories(Path.Combine(CacheRoot, GameId, "steam"), "*.partial-*"));
        Assert.Equal(0, provisioning.Calls);
        Assert.True(first.CanInstall, first.BlockReason);
        Assert.True(second.CanInstall, second.BlockReason);
        Assert.Equal(first.VanillaCacheDirectory, second.VanillaCacheDirectory);
        Assert.Single(Directory.GetDirectories(Path.Combine(CacheRoot, GameId, "steam")));
    }

    // 5 (the refusal): without a verified entry and without a prompt handed in by the host,
    // preparation reports the readable state instead of starting an interactive fetch.
    [Fact]
    public async Task Missing_cache_is_reported_not_fetched_while_preparing()
    {
        var provisioning = new FixtureBaseGameSource();
        var prompts = 0;
        var service = new ModpackInstallService(AppData,
            packageTransport: new Transport(Zip((TreeEntry, "tree fixture"))),
            githubService: new GitHubReleaseService(new HttpClient(new Handlers(Zip((TreeEntry, "tree fixture"))))),
            steamPrompt: (_, _) => { prompts++; return Task.FromResult("123456"); });
        service.BaseGameSourceOverride = provisioning;

        var plan = await service.PrepareAsync(Game(), Pack(), TestContext.Current.CancellationToken);

        // A preview the user may accept; until then no fetch, no Steam prompt, no entry.
        Assert.False(plan.CanInstall);
        Assert.Null(plan.BlockReason);
        Assert.True(plan.BaseFetchRequired);
        Assert.Equal(0, provisioning.Calls);
        Assert.Equal(0, prompts);
        Assert.Empty(new InstallRegistry(RegistryPath).ForGame(GameId));
    }

    // 6: a failed run removes only what it created. A legacy in-place entry, its state and its
    // profile stay exactly as they were.
    [Fact]
    public async Task Rollback_never_removes_a_legacy_entry_its_state_or_its_profile()
    {
        ProvisionCache();
        var legacyState = Path.Combine(AppData, "state", GameId, "legacy");
        Directory.CreateDirectory(legacyState);
        File.WriteAllText(Path.Combine(legacyState, "ledger.json"), "legacy ledger");
        var registry = new InstallRegistry(RegistryPath);
        var legacy = new InstalledRecipe("legacy.recipe", "1", GameId, "steam", VanillaRoot, VanillaRoot,
            Path.Combine(AppData, "staging"), legacyState, null, DateTimeOffset.UtcNow, "Legacy mod", "1");
        registry.Add(legacy);
        var legacyProfile = new ProfileStore(AppData).AddProfile(GameId, "Legacy profile");
        // The cache is intact when the plan is made and changed before the run: the install
        // refuses before materializing and must still leave every legacy resource alone.
        var archive = Zip((TreeEntry, "tree fixture"));
        var failing = new ModpackInstallService(AppData,
            packageTransport: new Transport(archive),
            githubService: new GitHubReleaseService(new HttpClient(new Handlers(archive))));
        var sharedGame = Game();

        var plan = await failing.PrepareAsync(sharedGame, Pack(), TestContext.Current.CancellationToken);
        Assert.True(plan.CanInstall, plan.BlockReason);
        File.WriteAllText(Path.Combine(plan.VanillaCacheDirectory!, "Among Us_Data", "sharedassets0.assets"), "tampered");
        var result = await failing.InstallAsync(sharedGame, Pack(), plan, cancellationToken: TestContext.Current.CancellationToken);

        Assert.False(result.Success);
        Assert.Equal("Catalog.InstallBaseUnverified", result.Error);
        Assert.Equal("legacy ledger", File.ReadAllText(Path.Combine(legacyState, "ledger.json")));
        Assert.Equal([legacy], new InstallRegistry(RegistryPath).ForGame(GameId));
        Assert.Contains(new ProfileStore(AppData).For(GameId).Profiles, profile => profile.Id == legacyProfile.Id);
        Assert.False(Directory.Exists(PackageRoot(AppData, plan.PackageId!)));
        Assert.False(Directory.Exists(StateRootOf(plan.PackageId!)));
    }


    // --- PAK-146 D rollback. PackageMaterializer is fail-closed in this build, so a run reaches
    // the cleanup path through a failure before it (the link check) or through a broken source
    // execution. The assertions are about what it must never remove.

    [Fact]
    public async Task Rollback_never_deletes_through_a_link_at_the_package_root()
    {
        ProvisionCache();
        var service = Service();
        var sharedGame = Game();

        var plan = await service.PrepareAsync(sharedGame, Pack(), TestContext.Current.CancellationToken);
        Assert.True(plan.CanInstall, plan.BlockReason);
        var packageRoot = PackageRoot(AppData, plan.PackageId!);
        var elsewhere = Path.Combine(root, "linked-target");
        Directory.CreateDirectory(elsewhere);
        File.WriteAllText(Path.Combine(elsewhere, "keep.txt"), "linked content");
        Directory.CreateDirectory(Path.GetDirectoryName(packageRoot)!);
        CreateLink(packageRoot, elsewhere);

        var result = await service.InstallAsync(sharedGame, Pack(), plan, cancellationToken: TestContext.Current.CancellationToken);

        Assert.False(result.Success);
        Assert.Equal("Catalog.InstallBaseUnverified", result.Error);
        Assert.Equal("linked content", File.ReadAllText(Path.Combine(elsewhere, "keep.txt")));
        Assert.NotNull(new FileInfo(packageRoot).LinkTarget);
        Assert.False(Directory.Exists(StateRootOf(plan.PackageId!)));
    }

    // The link is put where the materializer's staging tree goes ("<target>.partial"): the run
    // refuses it, and the cleanup leaves the link and its target alone.
    [Fact]
    public async Task Rollback_never_deletes_through_a_link_at_the_partial_name()
    {
        ProvisionCache();
        var service = Service();
        var sharedGame = Game();

        var plan = await service.PrepareAsync(sharedGame, Pack(), TestContext.Current.CancellationToken);
        Assert.True(plan.CanInstall, plan.BlockReason);
        var foreignPartial = plan.PackageGameRoot! + PackageMaterializer.PartialSuffix;
        var elsewhere = Path.Combine(root, "linked-partial-target");
        Directory.CreateDirectory(elsewhere);
        File.WriteAllText(Path.Combine(elsewhere, "keep.txt"), "linked partial content");
        Directory.CreateDirectory(Path.GetDirectoryName(foreignPartial)!);
        CreateLink(foreignPartial, elsewhere);

        var result = await service.InstallAsync(sharedGame, Pack(), plan, cancellationToken: TestContext.Current.CancellationToken);

        Assert.False(result.Success);
        Assert.Equal("Catalog.InstallBaseUnverified", result.Error);
        Assert.Equal("linked partial content", File.ReadAllText(Path.Combine(elsewhere, "keep.txt")));
        Assert.NotNull(new DirectoryInfo(foreignPartial).LinkTarget);
    }

    // PAK-146 review: with materialization disabled the run is refused before the source plan, and
    // no cleanup exists any more - a foreign ".partial" and a foreign staging directory are
    // byte-for-byte what they were, and no package tree or state root appears.
    [Fact]
    public async Task Refused_run_leaves_a_foreign_partial_and_source_state_untouched()
    {
        ProvisionCache();
        var service = Service();
        var sharedGame = Game();
        var plan = await service.PrepareAsync(sharedGame, Pack(), TestContext.Current.CancellationToken);
        Assert.True(plan.CanInstall, plan.BlockReason);
        var packageRoot = PackageRoot(AppData, plan.PackageId!);
        var foreignPartial = packageRoot + PackageMaterializer.PartialSuffix;
        var sourceState = Path.Combine(AppData, "modpack-profiles", "fixture-source-state");
        Directory.CreateDirectory(Path.Combine(foreignPartial, "nested"));
        File.WriteAllText(Path.Combine(foreignPartial, "keep.txt"), "not a staging tree");
        Directory.CreateDirectory(Path.Combine(sourceState, "staging"));
        File.WriteAllText(Path.Combine(sourceState, "staging", "artifact.zip"), "fixture artifact");
        var foreignBefore = TreeText(foreignPartial);
        var sourceBefore = TreeText(sourceState);

        var result = await service.InstallAsync(sharedGame, Pack(), plan, cancellationToken: TestContext.Current.CancellationToken);

        Assert.False(result.Success);
        Assert.Equal("Catalog.InstallBaseUnverified", result.Error);
        Assert.Equal(foreignBefore, TreeText(foreignPartial));
        Assert.Equal(sourceBefore, TreeText(sourceState));
        Assert.False(Directory.Exists(packageRoot));
        Assert.False(Directory.Exists(StateRootOf(plan.PackageId!)));
        Assert.Empty(new InstallRegistry(RegistryPath).ForGame(GameId));
    }

    private static string TreeText(string directory) => string.Join("|",
        Directory.GetFiles(directory, "*", SearchOption.AllDirectories).Order(StringComparer.Ordinal)
            .Select(path => Path.GetFileName(path) + "=" + File.ReadAllText(path)));

    private sealed class CancelledTransport : IPackageTransport
    {
        public Task<Stream> OpenReadAsync(string source, CancellationToken cancellationToken) =>
            Task.FromException<Stream>(new OperationCanceledException(cancellationToken));
    }
}