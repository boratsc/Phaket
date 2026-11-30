using System.Security.Cryptography;
using System.Text.Json;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Media.Imaging;
using Avalonia.Headless;
using Avalonia.VisualTree;
using CommunityToolkit.Mvvm.Input;
using Avalonia.Headless.XUnit;
using Avalonia.Threading;
using Phaket.Core.Catalog;
using Phaket.Core.Domain;
using Phaket.Core.Execution;
using Phaket.Core.Omrl;
using Phaket.Core.Platforms;
using Phaket.Core.Recipes;
using Phaket.Services;
using Phaket.ViewModels;
using Phaket.Views;

namespace Phaket.Tests;

// PAK-148/149: the catalog page's run context - a stop, a choice change or a late answer never
// lets one run's result land on another choice, and a stopped run writes nothing. (The gates that
// refused the disabled materialization and base fetch are gone with their re-enable in 0.1.)
// Fixtures and a temp app data only: no network, no Steam, no real game.
// One class, no parallel run: the fixture switches the process-wide localization service and the
// assembly already runs without test parallelization (AssemblyInfo).
public sealed class Pak148MaterializationGateTests : IDisposable
{
    private const string GameId = "among-us";
    private const string BuildId = "24302054";
    private const string Manifest = "1298083356997541927";
    private const string Version = "2026.8.18";
    private const string MiraUrl = "https://github.com/AU-Avengers/TOU-Mira/releases/download/1.7.3/TouMira.v1.7.3-x86-steam-itch.zip";

    private readonly string root = Directory.CreateTempSubdirectory("phaket-pak148-").FullName;
    private string AppData => Path.Combine(root, "appdata");
    private string GameRoot => Path.Combine(root, "steamapps", "common", "Among Us");

    public Pak148MaterializationGateTests()
    {
        Directory.CreateDirectory(AppData);
        Directory.CreateDirectory(Path.Combine(GameRoot, "Among Us_Data"));
        File.WriteAllText(Path.Combine(GameRoot, "Among Us_Data", "sharedassets0.assets"), "vanilla assets");
        File.WriteAllText(Path.Combine(GameRoot, "Among Us_Data", "level0"), "level");
        File.WriteAllBytes(Path.Combine(GameRoot, "Among Us.exe"), PeHeader(x64: false));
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
        using var db = new CatalogStore(Path.Combine(AppData, "catalog.db"));
        db.ReplaceAll(JsonSerializer.SerializeToElement(new[]
        {
            new
            {
                id = "build-fixture", gameId = GameId, store = "steam", versionLabel = Version,
                buildId = BuildId, depotIds = new[] { "945361" }, manifestIds = new[] { Manifest },
                branch = "public", availabilityStatus = "verified", source = "fixture",
                sourceReference = "fixture", confidence = 1.0, provenance = "fixture",
            }
        }), 1, null);
    }

    public void Dispose()
    {
        if (!Directory.Exists(root)) return;
        try { Directory.Delete(root, recursive: true); }
        catch (IOException ex) { throw new IOException($"temp tree could not be removed: {root}", ex); }
    }

    private static byte[] PeHeader(bool x64)
    {
        var bytes = new byte[512];
        void U16(int o, ushort v) => System.Buffers.Binary.BinaryPrimitives.WriteUInt16LittleEndian(bytes.AsSpan(o), v);
        void U32(int o, uint v) => System.Buffers.Binary.BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(o), v);
        U16(0, 0x5a4d); U32(0x3c, 0x80); U32(0x80, 0x4550);
        U16(0x84, x64 ? (ushort)0x8664 : (ushort)0x14c); U16(0x94, x64 ? (ushort)240 : (ushort)224);
        U16(0x98, x64 ? (ushort)0x20b : (ushort)0x10b); U32(0x98 + (x64 ? 108 : 92), 16);
        return bytes;
    }

    // Every file and every directory under a tree, content hashed: any side effect changes it.
    private static string Snapshot(string directory) => !Directory.Exists(directory) ? "<absent>" : string.Join("\n",
        Directory.EnumerateFileSystemEntries(directory, "*", SearchOption.AllDirectories)
            .OrderBy(path => path, StringComparer.Ordinal)
            .Select(path => Path.GetRelativePath(directory, path) + (Directory.Exists(path) && !File.Exists(path)
                ? "/"
                : "=" + Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(path))))));

    // Counts every request the install could make: a fetch of the base or of a package.
    private sealed class CountingTransport : IPackageTransport
    {
        public int Calls { get; private set; }
        public Task<Stream> OpenReadAsync(string url, CancellationToken cancellationToken)
        {
            Calls++;
            throw new InvalidOperationException("no transport call was expected: " + url);
        }
    }

    // Any GitHub request the fixture did not hand in by name is a request that would have left for
    // the real api.github.com: it stops the test and is counted, so a regression shows up as a
    // failure instead of a network call.
    private sealed class NoGitHubHandler : HttpMessageHandler
    {
        public int Calls { get; private set; }
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Calls++;
            throw new InvalidOperationException("a GitHub request left the fixture: " + request.RequestUri);
        }
    }

    // The verified entry for this exact build: a copy of the installation's own content, the
    // marker written last, so the prepare goes on to read the pack's release (what this test
    // measures). No file is fetched: the copy is the fixture of a fetch the user did earlier.
    private void SeedVerifiedCache()
    {
        Directory.CreateDirectory(CacheEntry);
        foreach (var file in Directory.EnumerateFiles(GameRoot, "*", SearchOption.AllDirectories))
        {
            var destination = Path.Combine(CacheEntry, Path.GetRelativePath(GameRoot, file));
            Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
            File.Copy(file, destination);
        }
        VanillaCache.WriteMarker(CacheEntry, new VanillaCacheMarker("steam", Version, Manifest, "fixture", DateTimeOffset.UtcNow));
        Assert.NotNull(VanillaTree.Verify(CacheEntry, "steam", Version, Manifest));
        // The real service refuses a cached build before it reads anything (PackageMaterializer);
        // its early refusal names no release, so nothing of the pack is queried here either.
    }

    private string CacheEntry => VanillaCache.DirectoryFor(Path.Combine(AppData, "vanilla-cache"), GameId, "steam", Version);

    // The release the pack names, with its one asset, so a prepare that reads it is counted here.
    private sealed class CountingHandler(string repository) : HttpMessageHandler
    {
        public int Calls { get; private set; }
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Calls++;
            var url = $"https://github.com/{repository}/releases/download/v1.0.0/mod.zip";
            return Task.FromResult(new HttpResponseMessage(System.Net.HttpStatusCode.OK)
            {
                Content = new ByteArrayContent(JsonSerializer.SerializeToUtf8Bytes(new[]
                {
                    new
                    {
                        id = 7, tag_name = "v1.0.0", name = "Release", published_at = "2026-01-01T00:00:00Z",
                        prerelease = false, draft = false,
                        assets = new[] { new { id = 42, name = "mod.zip", size = 12, browser_download_url = url } }
                    }
                }))
            });
        }
    }

    // Every entry under app data this run may have produced, content hashed. Only one tree is left
    // out: the public catalog's own cache, which the page's client writes while it reads and which
    // no install writes, so it is not a write of the page under test. The modpack-profiles tree is
    // compared with the rest: it is a plan's own write, and hiding it would hide that write.
    private static string[] Writes(string appData) => !Directory.Exists(appData) ? [] : Directory
        .EnumerateFileSystemEntries(appData, "*", SearchOption.AllDirectories)
        .Select(path => Path.GetRelativePath(appData, path) + (Directory.Exists(path) && !File.Exists(path)
            ? "/" : "=" + Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(path)))))
        .Where(path => !path.StartsWith("modpack-cache" + Path.DirectorySeparatorChar, StringComparison.Ordinal))
        .OrderBy(path => path, StringComparer.Ordinal).ToArray();

    // The reason the real prepare answered with here: a github mod this fixture's catalog does
    // not know is a missing position, not a disabled package.
    private const string ModReasonKey = "Catalog.InstallPlanFailed";

    // The text of every block a frame actually draws: one inside a hidden modal has no frame, and
    // a wrapped sentence is drawn as several lines over one origin, so it is read as one text.
    private static List<string> Shown(Window window)
    {
        var root = window.Presenter as Visual;
        return window.GetVisualDescendants().OfType<TextBlock>()
            .Where(block => block.Bounds.Width > 0)
            .Select(block => (
                Line: block.TranslatePoint(new Avalonia.Point(0, 0), window),
                Frame: root is null ? null : block.TranslatePoint(new Avalonia.Point(0, 0), root),
                Text: block.Text ?? ""))
            .Select(item => (item.Line, item.Frame, item.Text))
            .GroupBy(item => (item.Line, item.Frame))
            .Select(group => string.Concat(group.Select(item => item.Text)))
            .ToList();
    }

    // An awaited-only command completes before the response continuation is posted back to the
    // headless UI thread; pumping until the task is done lets the real service answer.
    private static async Task Run(IAsyncRelayCommand command)
    {
        var task = command.ExecuteAsync(null);
        var deadline = DateTime.UtcNow.AddSeconds(20);
        while (!task.IsCompleted && DateTime.UtcNow < deadline)
        {
            Dispatcher.UIThread.RunJobs();
            await Task.Delay(5);
        }
        Dispatcher.UIThread.RunJobs();
        Assert.True(task.IsCompleted, "command did not finish");
        await task;
        Dispatcher.UIThread.RunJobs();
    }

    // A late answer lands as the run's own end on whatever thread it was awaited on: pumping the
    // loop lets that end be observed, exactly as the page does.
    private static async Task SettleAsync()
    {
        for (var i = 0; i < 20; i++)
        {
            Dispatcher.UIThread.RunJobs();
            await Task.Delay(5);
        }
        Dispatcher.UIThread.RunJobs();
    }

    // A fixture of the plan the service finalizes over the pack's own mods (a missing position):
    // it read the catalog and the pack's archives and names the package tree it would have
    // materialized, but carries none of the feature's own code. The page renders such a plan from
    // its own key, with that plan's reason in the panel - never the raw code. This is a fixture;
    // nothing here prepares or installs anything, and its install answers a failure.
    private sealed class RefusedOverModsInstaller : IModpackInstallService
    {
        public int InstallCalls { get; private set; }
        public int PrepareCalls { get; private set; }
        public Task<ModpackInstallPlan> PrepareAsync(GameCatalogItem game, ModpackDefinition pack,
            CancellationToken cancellationToken = default)
        {
            PrepareCalls++;
            return Task.FromResult(new ModpackInstallPlan("test",
                ["Catalog.PlanCheck", "Catalog.PlanPrepare", "file.copy · BepInEx/plugins/Base Mod/mod.dll"], [],
                BlockReason: "Catalog.InstallPlanFailed", PackageGameRoot: "/package/game",
                VanillaCacheDirectory: "/cache/among-us", PackageId: "test-package", ProfileId: "test-profile",
                BaseVersion: "2026.8.18", PackageStateRoot: "/package/state"));
        }
        public Task<ModpackInstallResult> InstallAsync(GameCatalogItem game, ModpackDefinition pack,
            ModpackInstallPlan plan, IProgress<double>? progress = null, CancellationToken cancellationToken = default)
        {
            InstallCalls++;
            return Task.FromResult(new ModpackInstallResult(false, "", "Catalog.InstallPlanFailed"));
        }
    }

    // A service that names the engine's own code as the plan's reason (the real one answers in the
    // same shape now that the package tree it names is off in this build). The page maps the code
    // itself; the code is never drawn.
    private sealed class EngineCodeInstaller : IModpackInstallService
    {
        public int InstallCalls { get; private set; }
        public Task<ModpackInstallPlan> PrepareAsync(GameCatalogItem game, ModpackDefinition pack,
            CancellationToken cancellationToken = default) =>
            Task.FromResult(new ModpackInstallPlan("test",
                ["Catalog.PlanCheck", "Catalog.PlanPrepare", "file.copy · BepInEx/plugins/Base Mod/mod.dll"], [],
                BlockReason: Phaket.Core.Omrl.ErrorCodes.ArtifactMissing, PackageGameRoot: "/package/game",
                VanillaCacheDirectory: "/cache/among-us", PackageId: "test-package", ProfileId: "test-profile",
                BaseVersion: "2026.8.18", PackageStateRoot: "/package/state"));
        public Task<ModpackInstallResult> InstallAsync(GameCatalogItem game, ModpackDefinition pack,
            ModpackInstallPlan plan, IProgress<double>? progress = null, CancellationToken cancellationToken = default)
        {
            InstallCalls++;
            return Task.FromResult(new ModpackInstallResult(false, "", Phaket.Core.Omrl.ErrorCodes.ArtifactMissing));
        }
    }

    // A service whose prepare refuses the base before anything is read: the order is what the page
    // does not claim, the reason is the service's own.
    private sealed class UnverifiedBaseInstaller : IModpackInstallService
    {
        public int InstallCalls { get; private set; }
        public Task<ModpackInstallPlan> PrepareAsync(GameCatalogItem game, ModpackDefinition pack,
            CancellationToken cancellationToken = default) =>
            Task.FromResult(new ModpackInstallPlan("test", ["Catalog.PlanCheck"], [],
                BlockReason: "Catalog.InstallBaseUnverified", BaseFetchBlockReason: "Catalog.InstallBaseUnverified"));
        public Task<ModpackInstallResult> InstallAsync(GameCatalogItem game, ModpackDefinition pack,
            ModpackInstallPlan plan, IProgress<double>? progress = null, CancellationToken cancellationToken = default)
        {
            InstallCalls++;
            return Task.FromResult(new ModpackInstallResult(false, "", "Catalog.InstallBaseUnverified"));
        }
    }

    private GameCatalogItem InstalledGame()
    {
        var game = new GameCatalogItem(GameDefinitions.LoadAll().Single(item => item.Slug == GameId), "", "");
        game.Installations.Add(new SteamInstallation(new Installation("test", "steam-edition", GameRoot),
            new SteamAppManifest("945360", "Among Us", BuildId, "public", "1", "Among Us", 1),
            new SteamLibrary(root, false), GameAvailability.Installed));
        return game;
    }

    // Town of Us 1.7.3 names a game.provision for the pinned vanilla: the executor refuses it.
    private static Recipe Mira() => RecipeParser.ParseYaml(
        File.ReadAllText(Path.Combine(RecipeLibrary.Directory, "among-us-tou-mira-1.7.3.yaml")));

    // The shipped BepInEx loader recipe: files only, no provision.
    private static Recipe Loader() => RecipeParser.ParseYaml(
        File.ReadAllText(Path.Combine(RecipeLibrary.Directory, "among-us-bepinex-loader.yaml")));

    // A fresh instance each call: two packs are told apart by their instance, never by their id,
    // and a stop is only ever about the pack the page still holds.
    private static ModpackDefinition Pack() => new()
    {
        Id = "gate-pack", Name = "Gate pack", Author = "Test", Version = "1", GameId = GameId,
        Items =
        [
            new ModpackMod
            {
                Name = "Base Mod", Version = "1", Source = "github", Repository = "example/pak148",
                Tag = "v1.0.0", AssetId = "42", Link = "https://github.com/example/pak148/releases/download/v1.0.0/mod.zip",
            }
        ]
    };

    private static string Plaintext(string key) => LocalizationService.Instance[key];

    // The one switch this build makes: a plan needing a materialization is refused up front.
    [AvaloniaFact]
    public async Task A_recipe_that_needs_a_materialization_is_refused_before_any_side_effect()
    {
        // The message is read through the process-wide service, which another fixture may have
        // switched: pin the language instead of inheriting whatever ran before.
        var before = LocalizationService.Instance.CurrentLanguage;
        try
        {
            LocalizationService.Instance.CurrentLanguage = "pl-PL";
            var transport = new CountingTransport();
            var game = InstalledGame();
            var gameBefore = Snapshot(GameRoot);

            var install = new InstallViewModel(game, () => { }, AppData, transport) { UseDetectedInstall = true };
            install.SelectedRecipe = new RecipeOption(Mira(), "Town of Us Mira");
            Assert.True(install.IsMaterializationUnavailable, "the page must know this recipe cannot run here");
            Assert.False(install.CanStart, "the install button must not offer a refused plan");
            Assert.Equal(Plaintext("Install.PlanUnavailable"), install.PlanUnavailableText);

            // Invoked straight from code. The view's enabled state (IsEnabled="{Binding CanStart}") is
            // what says "no"; the command's guard is the second line and yields no status because the
            // page already shows the same reason in its PlanUnavailableText block.
            install.StartCommand.Execute(null);
            Dispatcher.UIThread.RunJobs();

            Assert.False(install.IsRunning);
            Assert.False(install.IsDone);
            Assert.Equal("", install.StatusMessage);
            Assert.Contains("paczk", install.PlanUnavailableText, StringComparison.Ordinal);
            // Not one byte left behind: no temp sandbox, no package directory, no state, no journal,
            // no lock, no download and no base fetch.
            Assert.Equal(0, transport.Calls);
            Assert.Equal(gameBefore, Snapshot(GameRoot));
            Assert.Equal("<absent>", Snapshot(Path.Combine(AppData, "packages")));
            Assert.Equal("<absent>", Snapshot(Path.Combine(AppData, "state")));
            Assert.Equal("<absent>", Snapshot(Path.Combine(AppData, "installs.json")));
        }
        finally { LocalizationService.Instance.CurrentLanguage = before; }
    }

    // The reason is bilingual and tells the download of the base apart from the package build.
    [AvaloniaFact]
    public void The_message_distinguishes_the_base_download_from_the_package()
    {
        var before = LocalizationService.Instance.CurrentLanguage;
        try
        {
            LocalizationService.Instance.CurrentLanguage = "pl-PL";
            var pl = LocalizationService.Instance["Install.PlanUnavailable"];
            Assert.Contains("paczk", pl, StringComparison.Ordinal);
            Assert.Contains("katalogu pakietów", pl, StringComparison.Ordinal);

            LocalizationService.Instance.CurrentLanguage = "en";
            var en = LocalizationService.Instance["Install.PlanUnavailable"];
            Assert.Contains("package", en, StringComparison.Ordinal);
            Assert.Contains("package catalog", en, StringComparison.Ordinal);
            Assert.NotEqual(pl, en);
        }
        finally { LocalizationService.Instance.CurrentLanguage = before; }
    }

    // The real service against fakes: the installation is not the cached build (a changed game
    // file), so the prepare answers its own "base unverified" reason before the package tree. That
    // answer may be retried, and a retry goes through the page's gate: no install, and the reason
    // stays where it was instead of being replaced by the package one. No network (a stray GitHub
    // request fails the test), and no write of the page, modpack-profiles included.
    [AvaloniaTheory]
    [InlineData("pl-PL", false)]
    [InlineData("en", true)]
    public async Task A_refused_plan_keeps_its_own_reason_and_retry_never_installs(string language, bool afterClose)
    {
        var before = LocalizationService.Instance.CurrentLanguage;
        try
        {
            LocalizationService.Instance.CurrentLanguage = language;
            SeedVerifiedCache();
            // The installation no longer matches its cached copy: a player's own edit is not vanilla.
            File.WriteAllText(Path.Combine(GameRoot, "Among Us_Data", "level0"), "edited by the player");
            var transport = new CountingTransport();
            // The real service, with its GitHub client pinned to a handler that refuses and counts
            // every request: a prepare that reached for the pack's release would fail here instead
            // of answering from api.github.com.
            var github = new NoGitHubHandler();
            var service = new ModpackInstallService(AppData, packageTransport: transport,
                githubService: new GitHubReleaseService(new HttpClient(github)));
            var viewModel = new ModpackCatalogViewModel(InstalledGame(), AppData, api: null, installer: service, autoLoad: false);
            var pack = Pack();
            viewModel.SelectedPack = pack;
            var gameBefore = Snapshot(GameRoot);
            var cacheBefore = Snapshot(CacheEntry);
            var writesBefore = Writes(AppData);
            try
            {
                await Run(viewModel.StartInstallCommand);
                // The prepare answered with its own reason: the panel names it, and the pack was not
                // marked "install refused" (nothing said its install is impossible in this build).
                Assert.True(viewModel.IsFailureOpen, "the real answer: " + viewModel.InstallErrorKey);
                Assert.Equal("Catalog.InstallBaseUnverified", viewModel.InstallErrorKey);
                Assert.False(viewModel.IsFailureFinal);
                Assert.Equal(LocalizationService.Instance["Catalog.Retry"], viewModel.RetryLabel);
                Assert.Equal(LocalizationService.Instance["Catalog.InstallBaseUnverified"], viewModel.InstallErrorText);
                Assert.False(viewModel.IsInstallRefused);
                Assert.False(viewModel.IsPlanOpen);

                if (afterClose)
                {
                    viewModel.CloseFailureCommand.Execute(null);
                    Assert.False(viewModel.IsFailureOpen);
                    Assert.Equal(LocalizationService.Instance["Catalog.ReadyTitle"], viewModel.ReadyTitle);
                }

                // Asking again shows the same answer and installs nothing: the gate is not bypassed.
                if (!afterClose) viewModel.CloseFailureCommand.Execute(null);
                await Run(viewModel.RetryInstallCommand);
                Assert.True(viewModel.IsFailureOpen);
                Assert.Equal("Catalog.InstallBaseUnverified", viewModel.InstallErrorKey);
                Assert.False(viewModel.IsInstallRunning);
                Assert.False(viewModel.IsPlanOpen);
                Assert.False(viewModel.IsProgressOpen);
                // No install, no download, no release query and no write: the base comparison
                // above and the page's own reads are the only work, modpack-profiles included.
                Assert.Equal(0, transport.Calls);
                Assert.Equal(0, github.Calls);
                Assert.Equal(writesBefore, Writes(AppData));
                Assert.Equal(gameBefore, Snapshot(GameRoot));
                Assert.Equal(cacheBefore, Snapshot(CacheEntry));
                Assert.Empty(new InstallRegistry(Path.Combine(AppData, "installs.json")).ForGame(GameId));
            }
            finally { viewModel.Dispose(); }
        }
        finally { LocalizationService.Instance.CurrentLanguage = before; }
    }

    // The active packs stay fail-closed (the tests above: a package-only plan and a refused base
    // fetch are refused before any side effect). This is the other side of the same contract, so
    // the review record names it: once a pack can be prepared again, a service that ignores its
    // token could still exist, and the page cannot undo what such a service wrote - the stop is
    // only honest if the service itself makes its write all-or-nothing. That needs an atomic
    // service contract; nothing here claims a success that hid it.

    // A same-page stop (the progress gate's own cancel) while the run works: the run's token is
    // cancelled, the stop's words are the page's, and nothing of a late answer is written. No
    // store record, no install registry, no package tree, no cache entry, no base fetch.
    [AvaloniaTheory]
    [InlineData("pl-PL")]
    [InlineData("en")]
    public async Task A_same_page_stop_keeps_the_stop_and_writes_nothing(string language)
    {
        var before = LocalizationService.Instance.CurrentLanguage;
        try
        {
            LocalizationService.Instance.CurrentLanguage = language;
            var installCalls = 0;
            var installer = new StubInstaller(() => installCalls++);
            StubInstaller.Answer = null;
            var viewModel = new ModpackCatalogViewModel(InstalledGame(), AppData, api: null,
                installer: installer, autoLoad: false);
            viewModel.SelectedPack = Pack();
            var writesBefore = Writes(AppData);

            // The plan is read and offered by the stub, so the confirmation is what the stop tests.
            await Run(viewModel.StartInstallCommand);
            Assert.True(viewModel.IsPlanOpen, viewModel.InstallErrorKey);
            _ = viewModel.ConfirmInstallCommand.ExecuteAsync(null);
            for (var waited = 0; waited < 200 && !viewModel.IsInstallRunning; waited++)
            {
                Dispatcher.UIThread.RunJobs();
                await Task.Delay(5);
            }
            Assert.True(viewModel.IsInstallRunning, "the confirmation never started the run");
            Assert.Equal(1, installCalls);

            viewModel.CancelPlanCommand.Execute(null);
            Dispatcher.UIThread.RunJobs();
            Assert.Equal("Catalog.InstallCancelled", viewModel.InstallErrorKey);
            Assert.True(viewModel.IsFailureFinal);
            Assert.False(viewModel.IsProgressOpen);
            // The stop's words are what the panel draws, not the key behind them.
            Assert.Equal(LocalizationService.Instance["Catalog.InstallCancelled"], viewModel.InstallErrorText);
            // A final answer never starts a run: the button only closes its panel.
            await Run(viewModel.RetryInstallCommand);
            Assert.False(viewModel.IsFailureOpen);
            Assert.Equal(1, installCalls);

            // The stub's late answer is the run's own end: nothing of it is written, and only
            // that end frees the page.
            StubInstaller.Answer?.Invoke();
            for (var waited = 0; waited < 200 && viewModel.IsInstallRunning; waited++)
            {
                Dispatcher.UIThread.RunJobs();
                await Task.Delay(5);
            }
            Assert.False(viewModel.IsInstallRunning);
            // The closed panel holds no reason (PAK-149: Pak149RunContextTests, the final close).
            Assert.Null(viewModel.InstallErrorKey);
            Assert.False(viewModel.IsFailureOpen);
            Assert.Null(viewModel.StatusKey);
            Assert.Equal(1, installCalls);
            // No file of this page's run and no registry row: the stop wrote nothing.
            Assert.Equal(writesBefore, Writes(AppData));
            Assert.Empty(new InstallRegistry(Path.Combine(AppData, "installs.json")).ForGame(GameId));
            Assert.Equal("<absent>", Snapshot(Path.Combine(AppData, "packages")));
            // The page is closed only now: a run still held is stopped by Dispose, never before the
            // late answer above was asserted.
            viewModel.Dispose();
        }
        finally { LocalizationService.Instance.CurrentLanguage = before; }
    }

    // A plan the page reads, answered when the test says so, whatever its token says (a tool may
    // ignore its stop). A prepare already stopped when it is made never answers at all.
    private sealed class LateAnswerInstaller : IModpackInstallService
    {
        private readonly List<TaskCompletionSource<ModpackInstallPlan>> answered = [];

        public int PrepareCalls => answered.Count;

        public int InstallCalls { get; private set; }

        public Task<ModpackInstallPlan> PrepareAsync(GameCatalogItem game, ModpackDefinition pack,
            CancellationToken cancellationToken = default)
        {
            var answer = new TaskCompletionSource<ModpackInstallPlan>(TaskCreationOptions.RunContinuationsAsynchronously);
            if (cancellationToken.IsCancellationRequested) return answer.Task;
            answered.Add(answer);
            return answer.Task;
        }

        public void Answer(int call, ModpackInstallPlan plan) => answered[call - 1].TrySetResult(plan);

        // The offered plan's own run: it only reads the gate these tests check.
        public Task<ModpackInstallResult> InstallAsync(GameCatalogItem game, ModpackDefinition pack,
            ModpackInstallPlan plan, IProgress<double>? progress = null, CancellationToken cancellationToken = default)
        {
            InstallCalls++;
            return Task.FromResult(new ModpackInstallResult(false, "", "Catalog.InstallFailed"));
        }
    }

    // A plan that only opens the page's gate: nothing of it is prepared or read by this test.
    private static ModpackInstallPlan OfferedPlan() => new("test", ["Catalog.PlanCheck"], [], ReadyForExecution: true);

    // The answer of a run that was stopped, in words that would leave a mark if it landed: a plan
    // needing a package this build cannot prepare refuses that pack ("Close" only), and a runnable
    // plan opens the page's gate. The service never fetches a base for a package (it materializes
    // the tree instead), so a preview would open a fetch consent nobody could make: a fixture of
    // that answer would assert a page the product does not have.
    private static ModpackInstallPlan LatePlan() => new("test", ["Catalog.PlanCheck"], [], ReadyForExecution: true,
        PackageGameRoot: "/package/game", VanillaCacheDirectory: "/cache/among-us",
        PackageId: "test-package", ProfileId: "test-profile", BaseVersion: "2026.8.18",
        PackageStateRoot: "/package/state");

    private static async Task UntilOpenAsync(ModpackCatalogViewModel viewModel)
    {
        for (var waited = 0; waited < 500 && !viewModel.IsPlanOpen; waited++)
        {
            Dispatcher.UIThread.RunJobs();
            await Task.Delay(10);
        }
        Assert.True(viewModel.IsPlanOpen, "the plan gate never opened: " + viewModel.InstallErrorKey);
    }

    // A run was stopped and its panel closed. The read that run was waiting for answers (a tool
    // may ignore its stop): nothing opens - not a plan, not a panel - and the pack is not refused
    // behind the user's back, nor told about an install nobody made.
    [AvaloniaFact]
    public async Task A_late_plan_after_a_close_opens_nothing()
    {
        var installer = new LateAnswerInstaller();
        var viewModel = new ModpackCatalogViewModel(InstalledGame(), AppData, api: null, installer: installer, autoLoad: false);
        var pack = Pack();
        viewModel.SelectedPack = pack;
        _ = viewModel.StartInstallCommand.ExecuteAsync(null);
        Dispatcher.UIThread.RunJobs();
        Assert.True(viewModel.IsProgressOpen);

        // The stop of the run and the close of its panel: the page is free again, its read too.
        viewModel.CancelPlanCommand.Execute(null);
        Dispatcher.UIThread.RunJobs();
        viewModel.CloseFailureCommand.Execute(null);
        Assert.False(viewModel.IsFailureOpen);
        Assert.False(viewModel.IsProgressOpen);
        Assert.False(viewModel.IsPlanPreparing);
        Assert.False(viewModel.IsInstallRunning);

        // The stopped run's read answers: it opens nothing, and nothing of it is recorded.
        installer.Answer(1, LatePlan());
        await SettleAsync();
        Assert.False(viewModel.IsPlanOpen);
        Assert.False(viewModel.IsFailureOpen);
        Assert.False(viewModel.IsInstallRefused);
        Assert.Null(viewModel.InstallErrorKey);
        Assert.False(viewModel.CanConfirmPlan);
        Assert.True(viewModel.CanInstallButton);
        Assert.Equal([], new ModpackStore(AppData).ForGame(GameId).Select(stored => stored.Name).ToArray());
        // One read: the first StartInstall reached the installer, and CancelPlan cancelled that
        // read's own token, so the second StartInstall was refused the page (IsPlanPreparing was
        // still set) and made no read. The late answer lands as the first read's answer, which the
        // page no longer waits for.
        Assert.Equal(1, installer.PrepareCalls);
        viewModel.Dispose();
    }

    // The same, with the next read already started when the stopped run's answer arrives: the
    // earlier answer is not the new read's, so it never opens a gate, a panel or a refusal.
    [AvaloniaFact]
    public async Task A_late_plan_after_a_stop_never_lands_on_the_next_read()
    {
        var installer = new LateAnswerInstaller();
        var viewModel = new ModpackCatalogViewModel(InstalledGame(), AppData, api: null, installer: installer, autoLoad: false);
        viewModel.SelectedPack = Pack();
        _ = viewModel.StartInstallCommand.ExecuteAsync(null);
        Dispatcher.UIThread.RunJobs();

        // The stop of the run and of its read, then the next read of the same pack.
        viewModel.CancelPlanCommand.Execute(null);
        Dispatcher.UIThread.RunJobs();
        viewModel.CloseFailureCommand.Execute(null);
        _ = viewModel.StartInstallCommand.ExecuteAsync(null);
        Dispatcher.UIThread.RunJobs();
        Assert.True(viewModel.IsPlanPreparing);

        // Two reads reached the installer: the stopped one and the one the page waits for now, so
        // answering the first can only land on that first, no longer current, read.
        Assert.Equal(2, installer.PrepareCalls);

        // The run that was stopped still owes an answer, and it arrives now.
        installer.Answer(1, LatePlan());
        await SettleAsync();
        Assert.False(viewModel.IsPlanOpen);
        Assert.False(viewModel.IsFailureOpen);
        Assert.False(viewModel.IsInstallRefused);
        Assert.True(viewModel.IsPlanPreparing, "the answer of the stopped read ended the new one");
        // The late answer ended nothing: the new read is still the page's own question.
        Assert.Equal(2, installer.PrepareCalls);

        // The new read's own answer is the one the page waits for, and its gate opens.
        installer.Answer(2, OfferedPlan());
        await UntilOpenAsync(viewModel);
        Assert.False(viewModel.IsFailureOpen);
        Assert.True(viewModel.CanConfirmPlan);
        Assert.Equal(2, installer.PrepareCalls);
        viewModel.Dispose();
    }

    // The stop of one read does not reach the read started for the next one: the earlier read is
    // cancelled for its own generation alone, so it never holds the new read's answer back.
    [AvaloniaFact]
    public async Task A_stop_never_keeps_a_later_reads_answer_from_landing()
    {
        var installer = new LateAnswerInstaller();
        var viewModel = new ModpackCatalogViewModel(InstalledGame(), AppData, api: null, installer: installer, autoLoad: false);
        viewModel.SelectedPack = Pack();

        // A run is stopped and closed, and the next read starts right after it: the stop answered
        // the earlier read, so the new one is the page's own question.
        _ = viewModel.StartInstallCommand.ExecuteAsync(null);
        Dispatcher.UIThread.RunJobs();
        viewModel.CancelPlanCommand.Execute(null);
        Dispatcher.UIThread.RunJobs();
        viewModel.CloseFailureCommand.Execute(null);
        Assert.False(viewModel.IsInstallRunning);
        _ = viewModel.StartInstallCommand.ExecuteAsync(null);
        Dispatcher.UIThread.RunJobs();
        Assert.True(viewModel.IsPlanPreparing);
        Assert.True(viewModel.IsProgressOpen);

        installer.Answer(2, OfferedPlan());
        await UntilOpenAsync(viewModel);
        Assert.True(viewModel.CanConfirmPlan);
        Assert.False(viewModel.IsFailureOpen);
        Assert.False(viewModel.IsInstallRefused);
        Assert.Equal(2, installer.PrepareCalls);
        viewModel.Dispose();
    }

    // An install answered when the test says so, whatever its token says: the run it was stopped with
    // lands as that run's own end, never as the page's answer.
    private sealed class LateInstallInstaller : IModpackInstallService
    {
        private TaskCompletionSource<ModpackInstallResult>? answer;

        public CancellationToken Token { get; private set; }

        public Task<ModpackInstallPlan> PrepareAsync(GameCatalogItem game, ModpackDefinition pack,
            CancellationToken cancellationToken = default) =>
            Task.FromResult(new ModpackInstallPlan("test", ["Catalog.PlanCheck"], [], ReadyForExecution: true));

        public Task<ModpackInstallResult> InstallAsync(GameCatalogItem game, ModpackDefinition pack,
            ModpackInstallPlan plan, IProgress<double>? progress = null, CancellationToken cancellationToken = default)
        {
            Token = cancellationToken;
            answer = new TaskCompletionSource<ModpackInstallResult>(TaskCreationOptions.RunContinuationsAsynchronously);
            return answer.Task;
        }

        public void Answer(ModpackInstallResult result) => answer!.TrySetResult(result);
    }

    // A service answering a success on demand, whatever its token says (see the test above).
    private sealed class StubInstaller(Action onInstall) : IModpackInstallService
    {
        public static Action? Answer;
        public Task<ModpackInstallPlan> PrepareAsync(GameCatalogItem game, ModpackDefinition pack,
            CancellationToken cancellationToken = default) =>
            Task.FromResult(new ModpackInstallPlan("test", ["Catalog.PlanCheck"], [], ReadyForExecution: true));
        public Task<ModpackInstallResult> InstallAsync(GameCatalogItem game, ModpackDefinition pack,
            ModpackInstallPlan plan, IProgress<double>? progress = null, CancellationToken cancellationToken = default)
        {
            onInstall();
            var answer = new TaskCompletionSource<ModpackInstallResult>(TaskCreationOptions.RunContinuationsAsynchronously);
            Answer = () => answer.TrySetResult(new ModpackInstallResult(true, "created-profile", null));
            return answer.Task;
        }
    }

    // PAK-149 review: the same door, for the install's own answer. A success of a run that was
    // stopped by a choice change is that run's end and nothing else: no record of the pack it was
    // started for is saved, no panel is opened over the new choice, and its plan or status is
    // never written. Only its end frees the page.
    [AvaloniaFact]
    public async Task A_late_install_success_after_a_choice_change_saves_nothing_and_opens_nothing()
    {
        var installer = new LateInstallInstaller();
        var viewModel = new ModpackCatalogViewModel(InstalledGame(), AppData, api: null, installer: installer, autoLoad: false);
        try
        {
            var a = Pack();
            var b = Pack();
            b.Id = "gate-pack-b";
            b.Name = "Gate pack B";
            viewModel.SelectedPack = a;
            await Run(viewModel.StartInstallCommand);
            Assert.True(viewModel.IsPlanOpen, viewModel.InstallErrorKey);
            _ = viewModel.ConfirmInstallCommand.ExecuteAsync(null);
            Dispatcher.UIThread.RunJobs();
            Assert.True(viewModel.IsInstallRunning);

            // The new choice stops A's run; B is not offered a run beside it.
            viewModel.SelectedPack = b;
            Assert.True(installer.Token.IsCancellationRequested, "the run of A continued after B was chosen");
            Assert.False(viewModel.IsFailureOpen);
            Assert.False(viewModel.CanInstallButton);

            installer.Answer(new ModpackInstallResult(true, "created-profile", null));
            await SettleAsync();
            Assert.False(viewModel.IsInstallRunning);
            Assert.False(viewModel.IsFailureOpen);
            Assert.Null(viewModel.InstallErrorKey);
            Assert.Null(viewModel.StatusKey);
            Assert.False(viewModel.IsPlanOpen);
            Assert.False(viewModel.IsDoneOpen); // PAK-150: no "Done" window for a stopped run
            Assert.Empty(new ModpackStore(AppData).ForGame(GameId));
            Assert.Equal("<absent>", Snapshot(Path.Combine(AppData, "packages")));
        }
        finally { viewModel.Dispose(); }
    }

    // PAK-149 review: the same door, for the panel's "Close". A success of a run the user stopped
    // on its own progress gate is not a success the page asks for: the panel stays closed, no store
    // record is written, and only the run's end frees the page.
    [AvaloniaFact]
    public async Task A_late_install_success_after_a_close_saves_nothing_and_opens_nothing()
    {
        var installer = new LateInstallInstaller();
        var viewModel = new ModpackCatalogViewModel(InstalledGame(), AppData, api: null, installer: installer, autoLoad: false);
        try
        {
            var pack = Pack();
            viewModel.SelectedPack = pack;
            await Run(viewModel.StartInstallCommand);
            Assert.True(viewModel.IsPlanOpen, viewModel.InstallErrorKey);
            _ = viewModel.ConfirmInstallCommand.ExecuteAsync(null);
            Dispatcher.UIThread.RunJobs();
            Assert.True(viewModel.IsInstallRunning);

            viewModel.CancelPlanCommand.Execute(null);
            Dispatcher.UIThread.RunJobs();
            Assert.True(viewModel.IsFailureOpen);
            Assert.Equal("Catalog.InstallCancelled", viewModel.InstallErrorKey);
            viewModel.CloseFailureCommand.Execute(null);
            Assert.False(viewModel.IsFailureOpen);
            Assert.True(viewModel.IsInstallRunning, "the close released a run that may still write");

            installer.Answer(new ModpackInstallResult(true, "created-profile", null));
            await SettleAsync();
            Assert.False(viewModel.IsInstallRunning);
            Assert.False(viewModel.IsFailureOpen);
            Assert.False(viewModel.IsProgressOpen);
            // The closed panel holds no reason (PAK-149: Pak149RunContextTests, the final close), and
            // nothing of the late success is anything else.
            Assert.Null(viewModel.InstallErrorKey);
            Assert.Null(viewModel.StatusKey);
            Assert.False(viewModel.IsDoneOpen); // PAK-150: no "Done" window for a closed run
            Assert.Empty(new ModpackStore(AppData).ForGame(GameId));
            Assert.Empty(new InstallRegistry(Path.Combine(AppData, "installs.json")).ForGame(GameId));
            Assert.Equal("<absent>", Snapshot(Path.Combine(AppData, "packages")));
        }
        finally { viewModel.Dispose(); }
    }

    // A plan read for one pack, and a choice change before its answer: the read is stopped, so its
    // answer neither opens a gate for the new pack nor is used to refuse it. Nothing is written.
    [AvaloniaTheory]
    [InlineData("pl-PL")]
    [InlineData("en")]
    public async Task A_plan_read_for_another_pack_never_lands_on_the_new_choice(string language)
    {
        var before = LocalizationService.Instance.CurrentLanguage;
        try
        {
            LocalizationService.Instance.CurrentLanguage = language;
            // A controlled read: A's answer is only given once B's own read has started, so it
            // provably answers after the choice changed instead of racing it.
            var installer = new LateAnswerInstaller();
            var viewModel = new ModpackCatalogViewModel(InstalledGame(), AppData, api: null, installer: installer, autoLoad: false);
            var a = Pack();
            var b = Pack();
            b.Id = "gate-pack-b";
            b.Name = "Gate pack B";
            viewModel.SelectedPack = a;

            // A's read starts and is left unanswered; B is chosen before that answer exists.
            _ = viewModel.StartInstallCommand.ExecuteAsync(null);
            Dispatcher.UIThread.RunJobs();
            Assert.True(viewModel.IsPlanPreparing);
            Assert.Equal(1, installer.PrepareCalls);
            viewModel.SelectedPack = b;
            Assert.False(viewModel.IsPlanOpen);
            Assert.False(viewModel.IsFailureOpen);

            // B is asked for its own plan: that is the live read now, and it stays unanswered too.
            _ = viewModel.StartInstallCommand.ExecuteAsync(null);
            Dispatcher.UIThread.RunJobs();
            Assert.True(viewModel.IsPlanPreparing);
            Assert.Equal(2, installer.PrepareCalls);

            // Only now does A's read answer: not A's plan, not a refusal for B, and B's read is
            // still the page's question.
            installer.Answer(1, LatePlan());
            await SettleAsync();
            Assert.False(viewModel.IsPlanOpen);
            Assert.False(viewModel.IsFailureOpen);
            Assert.False(viewModel.IsInstallRefused);
            Assert.True(viewModel.IsPlanPreparing, "the answer of A's read ended B's read");

            // B's own answer is the one the page waits for: its gate opens, with no install.
            installer.Answer(2, OfferedPlan());
            await UntilOpenAsync(viewModel);
            Assert.True(viewModel.IsPlanOpen);
            Assert.True(viewModel.CanConfirmPlan);
            Assert.False(viewModel.IsFailureOpen);
            Assert.False(viewModel.IsInstallRefused);
            Assert.Equal(2, installer.PrepareCalls);
            Assert.Equal(0, installer.InstallCalls);
            Assert.Equal("<absent>", Snapshot(Path.Combine(AppData, "state")));
            viewModel.Dispose();
        }
        finally { LocalizationService.Instance.CurrentLanguage = before; }
    }

    // A base the service could not read is NOT the package refusal: the card says what stopped this
// pack (the plan's own reason) and does not open with "this build cannot prepare the package".
    [AvaloniaTheory]
    [InlineData("pl-PL")]
    [InlineData("en")]
    public async Task A_plan_blocked_before_the_package_keeps_its_own_reason_on_the_card(string language)
    {
        var before = LocalizationService.Instance.CurrentLanguage;
        try
        {
            LocalizationService.Instance.CurrentLanguage = language;
            var viewModel = new ModpackCatalogViewModel(InstalledGame(), AppData, api: null,
                installer: new UnverifiedBaseInstaller(), autoLoad: false);
            viewModel.SelectedPack = Pack();

            await Run(viewModel.StartInstallCommand);

            Assert.True(viewModel.IsFailureOpen, viewModel.InstallErrorKey);
            Assert.Equal("Catalog.InstallBaseUnverified", viewModel.InstallErrorKey);
            // Read before the answer: a retry may help, and nothing is parked as impossible.
            Assert.False(viewModel.IsFailureFinal);
            Assert.False(viewModel.IsInstallRefused);
            Assert.False(viewModel.IsInstallRunning);
            Assert.False(viewModel.IsPlanPreparing);

            viewModel.CloseFailureCommand.Execute(null);
            Assert.False(viewModel.IsFailureOpen);
            Assert.Equal(LocalizationService.Instance["Catalog.ReadyTitle"], viewModel.ReadyTitle);
            viewModel.Dispose();
        }
        finally { LocalizationService.Instance.CurrentLanguage = before; }
    }

    // The card's own sentence names the running refusal instead of promising a package problem:
    // the two disabled features do not share it, and each keeps its full reason in the panel.
    [AvaloniaFact]
    public void The_refused_card_does_not_promise_a_package_for_every_reason()
    {
        var before = LocalizationService.Instance.CurrentLanguage;
        try
        {
            LocalizationService.Instance.CurrentLanguage = "pl-PL";
            foreach (var (reason, forbidden) in new[]
            {
                ("Catalog.InstallPackageUnavailable", new[] { "pobrać", "pobranie" }),
                ("Catalog.InstallBaseFetchUnavailable", new[] { "paczk" }),
            })
            {
                var first = LocalizationService.Instance["Catalog.ReadyRefusedDescription"];
                // The ready card is the template with this pack's own reason in it, and the reason
                // of a refused pack is the one thing the template never says by itself.
                Assert.Contains("{reason}", first, StringComparison.Ordinal);
                var card = first.Replace("{reason}", Short(first + reason, reason), StringComparison.Ordinal);
                Assert.Contains(Short(LocalizationService.Instance[reason], reason), card, StringComparison.Ordinal);
                Assert.DoesNotContain(forbidden[0], first, StringComparison.OrdinalIgnoreCase);
            }
            Assert.NotEqual(Short(LocalizationService.Instance["Catalog.ReadyRefusedDescription"], "Catalog.InstallPackageUnavailable"),
                Short(LocalizationService.Instance["Catalog.ReadyRefusedDescription"], "Catalog.InstallBaseFetchUnavailable"));
        }
        finally { LocalizationService.Instance.CurrentLanguage = before; }

        static string Short(string template, string key)
        {
            var text = LocalizationService.Instance[key];
            var end = text.IndexOf(". ", StringComparison.Ordinal);
            return end < 0 ? text : text[..(end + 1)];
        }
    }

    // A recipe without any provision plans and installs exactly as before; the page never claims
    [AvaloniaFact]
    public async Task A_file_only_recipe_is_not_mistaken_for_a_refused_materialization()
    {
        var recipe = Loader();
        Assert.DoesNotContain(recipe.Steps, step => step.Use == "game.provision");
        var transport = new CountingTransport();
        var game = InstalledGame();
        var gameBefore = Snapshot(GameRoot);
        var install = new InstallViewModel(game, () => { }, AppData, transport) { UseDetectedInstall = true };
        install.SelectedRecipe = new RecipeOption(recipe, "BepInEx loader");
        Assert.False(install.IsMaterializationUnavailable);
        Assert.True(install.CanStart);

        await install.StartCommand.ExecuteAsync(null);
        Dispatcher.UIThread.RunJobs();

        // The recipe's own artifacts were asked for (its source is remote); what did not happen is
        // a provision, and the page never blamed the disabled materialization.
        Assert.True(transport.Calls > 0);
        Assert.False(install.IsDone);
        Assert.NotEqual(Plaintext("Install.PlanUnavailable"), install.StatusMessage);
        Assert.Equal(gameBefore, Snapshot(GameRoot));
    }

    // The install page itself: the refused recipe is visible before anything runs and the button
    // never offers it. The bindings are the contract: CanInstallNow drives IsEnabled, StartLabel
    // is the button's own text, and the two texts are not one sentence. Both are bilingual.
    [AvaloniaTheory]
    [InlineData("pl-PL")]
    [InlineData("en")]
    public async Task The_install_page_shows_the_refused_plan_instead_of_offering_it(string language)
    {
        var before = LocalizationService.Instance.CurrentLanguage;
        try
        {
            LocalizationService.Instance.CurrentLanguage = language;
            var transport = new CountingTransport();
            var gameBefore = Snapshot(GameRoot);
            var install = new InstallViewModel(InstalledGame(), () => { }, AppData, transport) { UseDetectedInstall = true };
            install.SelectedRecipe = new RecipeOption(Mira(), "Town of Us Mira");
            Assert.True(install.IsMaterializationUnavailable);
            Assert.False(install.CanStart);
            Assert.False(install.CanInstallNow);
            var notAvailable = language == "pl-PL" ? "Niedostępne w tej wersji" : "Not available in this build";
            Assert.Equal(notAvailable, install.StartLabel);
            Assert.Equal(notAvailable, Plaintext("Install.NotAvailable"));
            Assert.NotEqual(install.StartLabel, Plaintext("Install.Start"));
            Assert.Equal(Plaintext("Install.PlanUnavailableTitle"), install.PlanUnavailableTitle);
            Assert.NotEqual(install.PlanUnavailableTitle, install.PlanUnavailableText);
            // The wizard installs into a test folder only; a full package is built in the package catalog.
            Assert.Contains(language == "pl-PL" ? "katalogu pakietów" : "package catalog",
                install.PlanUnavailableText, StringComparison.Ordinal);

            // A recipe without a provision gets its ordinary button back.
            install.SelectedRecipe = new RecipeOption(Loader(), "BepInEx loader");
            Assert.False(install.IsMaterializationUnavailable);
            Assert.True(install.CanInstallNow);
            Assert.Equal(Plaintext("Install.Start"), install.StartLabel);

            Assert.Equal(0, transport.Calls);
            Assert.Equal(gameBefore, Snapshot(GameRoot));
            Assert.Equal("<absent>", Snapshot(Path.Combine(AppData, "packages")));
            Assert.Equal("<absent>", Snapshot(Path.Combine(AppData, "state")));
        }
        finally { LocalizationService.Instance.CurrentLanguage = before; }
    }

}