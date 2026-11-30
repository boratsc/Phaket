using System.Diagnostics;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Threading;
using Avalonia.VisualTree;
using CommunityToolkit.Mvvm.Input;
using Phaket.Core.Domain;
using Phaket.Core.Execution;
using Phaket.Core.Launch;
using Phaket.Core.Omrl;
using Phaket.Core.Platforms;
using Phaket.Core.Platforms.SteamShortcuts;
using Phaket.Services;
using Phaket.ViewModels;

namespace Phaket.Tests;

// PAK-146 D: the game page chooses vanilla or a package, prepares a missing tree with visible
// byte progress and cancellation, and never substitutes vanilla after a package failure.
public sealed class Pak146PackageUiTests : IDisposable
{
    private readonly string root = Directory.CreateTempSubdirectory("phaket-package-ui-").FullName;
    private readonly string appData = Path.Combine(Path.GetTempPath(), "phaket-package-ui-app-" + Guid.NewGuid().ToString("N"));
    private string Store => Path.Combine(root, "processes.json");
    private string VanillaRoot => Path.Combine(root, "vanilla");

    private static GameDefinition Definition(bool shared = false)
    {
        var mode = shared
            ? new SavesIsolationMode(SavesIsolationMode.Shared, Reason: "fixture-shared-saves")
            : new SavesIsolationMode(SavesIsolationMode.EnvRedirect, ["HOME", "XDG_CONFIG_HOME"]);
        return new GameDefinition("among-us", ["BepInEx/**"],
            StoreIds: new Dictionary<string, string> { ["steam"] = "945360" },
            MainExecutable: "Among Us.exe",
            SavesIsolation: new SavesIsolation(new Dictionary<string, SavesIsolationMode>
            {
                ["linux"] = mode,
                ["windows"] = shared ? mode : new SavesIsolationMode(SavesIsolationMode.Shared, Reason: "fixture-windows-shared"),
            }));
    }

    private GameCatalogItem Item(bool shared = false, IReadOnlyList<string>? platforms = null)
    {
        Directory.CreateDirectory(VanillaRoot);
        if (!File.Exists(Path.Combine(VanillaRoot, "Among Us.exe")))
            File.WriteAllText(Path.Combine(VanillaRoot, "Among Us.exe"), "fixture");
        var definition = Definition(shared);
        var item = new GameCatalogItem(platforms is null ? definition : definition with { Platforms = platforms }, "", "");
        item.Detected = new SteamInstallation(new Installation("steam-945360", "among-us", VanillaRoot),
            new SteamAppManifest("945360", "Among Us", "1", "public", "555", "Among Us", 1, null, 0),
            new SteamLibrary(Path.Combine(root, "steam"), false), GameAvailability.Moddable);
        return item;
    }

    private GameViewModel Vm(GameCatalogItem item, PackageSessionState? session = null)
    {
        Directory.CreateDirectory(appData);
        return new GameViewModel(item, () => { }, appDataRoot: appData, packageSession: session)
        {
            Launch = new LaunchService(Store),
            HostOs = OperatingSystem.IsWindows() ? "windows" : "linux",
            SteamHome = Path.Combine(root, "home"),
            SteamRoots = [],
        };
    }

    private string Cache(string name)
    {
        var directory = Path.Combine(root, name);
        Directory.CreateDirectory(directory);
        var executable = Path.Combine(directory, "Among Us.exe");
        if (OperatingSystem.IsWindows())
        {
            File.Copy(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), "ping.exe"), executable);
        }
        else
        {
            File.WriteAllText(executable,
                "#!/bin/sh\nprintf 'HOME=%s\\nXDG_CONFIG_HOME=%s\\nPWD=%s\\n' \"$HOME\" \"$XDG_CONFIG_HOME\" \"$PWD\" > \"$(dirname \"$0\")/launch-env.txt\"\nsleep 30\n");
            File.SetUnixFileMode(executable, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }
        VanillaCache.WriteMarker(directory, new VanillaCacheMarker("steam", "2026.8.18", "555", "test", DateTimeOffset.UtcNow));
        return directory;
    }

    private void AddPackage(string id, string name, string cache)
    {
        new InstallRegistry(Path.Combine(appData, "installs.json")).Add(new InstalledRecipe(
            "recipe-" + id, "1.0.0", "among-us", "steam", VanillaRoot,
            Path.Combine(root, "profiles", id), Path.Combine(root, "staging", id),
            Path.Combine(root, "state", id), null, DateTimeOffset.UnixEpoch,
            PackageId: id, PackageName: name, VanillaCacheDirectory: cache));
    }

    private string Target(string id) => Path.Combine(appData, "state", "packages", "among-us", id);

    private static GamePackageChoice Package(GameViewModel vm, string id) =>
        vm.PackageChoices.Single(choice => !choice.IsVanilla && choice.Key == "package:" + id);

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
    }

    private static async Task<string> WaitForFile(string path)
    {
        var deadline = DateTime.UtcNow.AddSeconds(15);
        while (!File.Exists(path) && DateTime.UtcNow < deadline) await Task.Delay(50);
        Assert.True(File.Exists(path), $"missing fixture output: {path}");
        return await File.ReadAllTextAsync(path);
    }

    private void StopFixtures()
    {
        foreach (var record in new ProcessTracker(Store).Load())
        {
            try
            {
                using var process = Process.GetProcessById(record.Pid);
                process.Kill(entireProcessTree: true);
                process.WaitForExit(5000);
            }
            catch (Exception e) when (e is ArgumentException or InvalidOperationException or System.ComponentModel.Win32Exception) { }
        }
    }

    [AvaloniaFact]
    public void Selector_IsHiddenWithoutPackages()
    {
        var vm = Vm(Item());
        var window = new Window { Width = 1280, Height = 800, Content = new Phaket.Views.GameView { DataContext = vm } };
        window.Show();
        try
        {
            Dispatcher.UIThread.RunJobs();
            var selector = window.GetVisualDescendants().OfType<ComboBox>()
                .Single(control => control.Name == "PackageSelector");
            Assert.False(vm.HasPackages);
            Assert.Single(vm.PackageChoices);
            Assert.True(vm.SelectedPackage!.IsVanilla);
            Assert.False(selector.IsEffectivelyVisible);
        }
        finally { window.Close(); }
    }

    [AvaloniaFact]
    public void Selector_ShowsVanillaAndTwoPackages()
    {
        var cache = Cache("cache-list");
        AddPackage("server-a", "Serwer A", cache);
        AddPackage("server-b", "Serwer B", cache);
        var vm = Vm(Item());
        var window = new Window { Width = 1280, Height = 800, Content = new Phaket.Views.GameView { DataContext = vm } };
        window.Show();
        try
        {
            Dispatcher.UIThread.RunJobs();
            var selector = window.GetVisualDescendants().OfType<ComboBox>()
                .Single(control => control.Name == "PackageSelector");
            Assert.True(vm.HasPackages);
            Assert.Equal(3, vm.PackageChoices.Count);
            Assert.True(vm.PackageChoices[0].IsVanilla);
            Assert.Same(vm.PackageChoices[0], vm.SelectedPackage);
            Assert.Contains(vm.PackageChoices, choice => choice.Name == "Serwer A");
            Assert.Contains(vm.PackageChoices, choice => choice.Name == "Serwer B");
            Assert.False(string.IsNullOrWhiteSpace(Package(vm, "server-a").Label));
            Assert.Same(vm.SelectedPackage, selector.SelectedItem);
            Assert.True(selector.IsEffectivelyVisible);
            Assert.Equal(3, selector.ItemsSource!.Cast<object>().Count());
        }
        finally { window.Close(); }
    }

    [AvaloniaFact]
    public void Selection_LastsAcrossPageRecreationWithinOneSession()
    {
        var cache = Cache("cache-session");
        AddPackage("server-a", "Serwer A", cache);
        var session = new PackageSessionState();
        var first = Vm(Item(), session);
        first.SelectedPackage = Package(first, "server-a");

        var reopened = Vm(Item(), session);
        Assert.Same(Package(reopened, "server-a"), reopened.SelectedPackage);

        var otherSession = Vm(Item(), new PackageSessionState());
        Assert.True(otherSession.SelectedPackage!.IsVanilla);
    }

    // PAK-146 (re-enabled in 0.1): "Graj" on a chosen package builds its tree beside the game from
    // the vanilla cache and starts the game from that tree, never through Steam.
    [AvaloniaFact]
    public async Task SelectedPackage_MaterializesAndLaunchesFromPreparedRoot()
    {
        var cache = Cache("cache-launch");
        AddPackage("server-a", "Serwer A", cache);
        var vm = Vm(Item());
        vm.SelectedPackage = Package(vm, "server-a");
        vm.HelperArguments = OperatingSystem.IsWindows() ? "-n 30 127.0.0.1" : "";
        var steamCalls = SteamLaunchGuard.RequestedUris.Count;
        try
        {
            await Run(vm.PlayCommand);

            var target = Target("server-a");
            Assert.True(File.Exists(Path.Combine(target, "Among Us.exe")));
            Assert.False(Directory.Exists(target + PackageMaterializer.PartialSuffix));
            Assert.True(vm.SelectedPackageIsReady);
            Assert.Equal(target, vm.PackageLaunchRoot);
            Assert.True(vm.LastLaunch is { Started: true }, vm.LastLaunch?.Failure);
            Assert.Equal(LocalizationService.Instance["Game.PackageLaunched"], vm.StatusMessage);
            Assert.Equal(steamCalls, SteamLaunchGuard.RequestedUris.Count);
            Assert.False(vm.IsPreparingPackage);
        }
        finally { StopFixtures(); }
    }

    [AvaloniaFact]
    public async Task PrepareCommand_BuildsTheTreeAndSaysReadyInBothLanguages()
    {
        var language = LocalizationService.Instance.CurrentLanguage;
        try
        {
            var cache = Cache("cache-ready-notice");
            AddPackage("server-a", "Serwer A", cache);
            var vm = Vm(Item());
            vm.SelectedPackage = Package(vm, "server-a");
            LocalizationService.Instance.CurrentLanguage = "pl-PL";
            await Run(vm.PreparePackageCommand);
            Assert.Equal(LocalizationService.Instance["Game.PackageReady"], vm.StatusMessage);
            Assert.True(File.Exists(Path.Combine(Target("server-a"), "Among Us.exe")));
            Assert.True(vm.SelectedPackageIsReady);
            Assert.False(vm.CanPreparePackage);
            LocalizationService.Instance.CurrentLanguage = "en";
            foreach (var banned in new[] { "materializ", "reflink", "CoW", "ARTIFACT" })
                Assert.DoesNotContain(banned, LocalizationService.Instance["Game.PackageReady"], StringComparison.OrdinalIgnoreCase);
        }
        finally
        {
            LocalizationService.Instance.CurrentLanguage = language;
        }
    }

    [AvaloniaFact]
    public async Task Cancellation_ShowsMessageAndLeavesNoPartialTree()
    {
        var cache = Cache("cache-cancel");
        AddPackage("server-a", "Serwer A", cache);
        var vm = Vm(Item());
        vm.SelectedPackage = Package(vm, "server-a");
        var steamCalls = SteamLaunchGuard.RequestedUris.Count;
        // The materializer is replaced only to answer "cancelled": no provider, no I/O, no tree.
        vm.MaterializerOverride = (_, _, _, ct) => Task.FromException<IReadOnlyList<string>>(
            new OperationCanceledException(ct));

        await Run(vm.PreparePackageCommand);

        Assert.Equal(LocalizationService.Instance["Game.PackagePrepareCancelled"], vm.StatusMessage);
        Assert.NotEqual(CoreRefusal, vm.StatusMessage);
        Assert.False(Directory.Exists(Target("server-a")));
        Assert.False(Directory.Exists(Target("server-a") + PackageMaterializer.PartialSuffix));
        Assert.False(vm.IsPreparingPackage);
        Assert.Equal(0, vm.PackageProgress);
        Assert.Equal("", vm.PackageProgressText);
        Assert.True(vm.CanPreparePackage);
        Assert.Null(vm.LastLaunch);
        Assert.Equal(steamCalls, SteamLaunchGuard.RequestedUris.Count);
    }

    // A leftover tree beside the target is a name in the user's own folder: neither the real
    // materializer nor the page ever picks it up, completes it or deletes it.
    [AvaloniaFact]
    public async Task Retry_NeverPicksOrDeletesALeftoverBesideTheTarget()
    {
        var cache = Cache("cache-retry");
        AddPackage("server-a", "Serwer A", cache);
        var vm = Vm(Item());
        vm.SelectedPackage = Package(vm, "server-a");
        var orphan = Target("server-a") + PackageMaterializer.PartialSuffix + "-old-killed";
        Directory.CreateDirectory(orphan);
        File.WriteAllText(Path.Combine(orphan, "old.txt"), "previous package");
        var partial = Target("server-a") + PackageMaterializer.PartialSuffix;
        Directory.CreateDirectory(partial);
        File.WriteAllText(Path.Combine(partial, "keep.txt"), "someone else's folder");

        // A refusing materializer (the real one) then the real one again: both answers leave it be.
        vm.MaterializerOverride = (_, _, _, _) => throw new IOException("simulated killed promotion");
        await Run(vm.PreparePackageCommand);
        Assert.Equal(LocalizationService.Instance["Game.PackagePrepareFailed"], vm.StatusMessage);
        Assert.True(Directory.Exists(orphan));

        vm.MaterializerOverride = null;
        await Run(vm.PreparePackageCommand);

        // The real materializer stops before writing and names a leftover; it never adopts one.
        Assert.NotEqual(LocalizationService.Instance["Game.PackageReady"], vm.StatusMessage);
        Assert.Contains(PackageMaterializer.PartialSuffix, vm.StatusMessage);
        Assert.Equal("previous package", File.ReadAllText(Path.Combine(orphan, "old.txt")));
        Assert.Equal("someone else's folder", File.ReadAllText(Path.Combine(partial, "keep.txt")));
        Assert.False(Directory.Exists(Target("server-a")));
        Assert.False(vm.SelectedPackageIsReady);
    }

    [AvaloniaFact]
    public async Task BlockedByParallelPolicy_ShowsReason()
    {
        // PAK-146 review: the prepared tree is a fixture here (materialization is disabled). A
        // second instance is refused by the matrix, which never writes into the package.
        var cache = Cache("cache-blocked");
        AddPackage("server-a", "Serwer A", cache);
        var target = Target("server-a");
        Directory.CreateDirectory(target);
        File.Copy(Path.Combine(cache, "Among Us.exe"), Path.Combine(target, "Among Us.exe"));
        var vm = Vm(Item(shared: true));
        vm.SelectedPackage = Package(vm, "server-a");
        vm.HelperArguments = OperatingSystem.IsWindows() ? "-n 30 127.0.0.1" : "";
        var context = new ParallelLaunchContext(vm.Game.Definition, "steam", vm.HostOs);
        try
        {
            var first = vm.Launch.LaunchExecutable(Path.Combine(target, "Among Us.exe"), target, "945360", "first",
                vm.HelperArguments, environment: null, savesShared: true, parallelLaunch: context);
            Assert.True(first.Started, first.Failure);
            var deadline = DateTime.UtcNow.AddSeconds(10);
            while (vm.Launch.Tracked("945360") is null && DateTime.UtcNow < deadline) await Task.Delay(10);
            Assert.NotNull(vm.Launch.Tracked("945360"));

            await Run(vm.PlayCommand);

            Assert.True(vm.LastLaunch!.BlockedByParallelPolicy);
            Assert.Equal("shared-saves", vm.LastLaunch.ParallelLaunchReasonCode);
            Assert.Equal(vm.LastLaunch.ParallelLaunchReason!.Message(LocalizationService.Instance.CurrentLanguage), vm.StatusMessage);
            Assert.Single(new ProcessTracker(Store).Load());
        }
        finally { StopFixtures(); }
    }

    [AvaloniaFact]
    public void RendersSelectorPreparationAndErrorAt1280x800()
    {
        var cache = Cache("cache-render");
        AddPackage("server-a", "Serwer A", cache);
        var vm = Vm(Item());
        vm.SelectedPackage = Package(vm, "server-a");
        var window = new Window { Width = 1280, Height = 800, Content = new Phaket.Views.GameView { DataContext = vm } };
        window.Show();
        try
        {
            Dispatcher.UIThread.RunJobs();
            RenderArtifacts.Save(window, "pak146-package-selector-1280x800.png");

            vm.IsPreparingPackage = true;
            vm.PackageProgress = 37;
            vm.PackageProgressText = "39 321 B / 106 272 B";
            Dispatcher.UIThread.RunJobs();
            var scroll = window.GetVisualDescendants().OfType<ScrollViewer>().First();
            scroll.ScrollToEnd();
            Dispatcher.UIThread.RunJobs();
            RenderArtifacts.Save(window, "pak146-package-preparing-1280x800.png");

            vm.IsPreparingPackage = false;
            vm.StatusMessage = LocalizationService.Instance["Game.PackagePrepareCancelled"];
            Dispatcher.UIThread.RunJobs();
            scroll.ScrollToEnd();
            Dispatcher.UIThread.RunJobs();
            RenderArtifacts.Save(window, "pak146-package-error-1280x800.png");
        }
        finally { window.Close(); }
    }

    [Fact]
    public void PackageUiTextsAreBilingualAndPlain()
    {
        string[] keys =
        [
            "Game.Vanilla", "Game.PackageLabel", "Game.PlayingVersion", "Game.SelectPackage",
            "Game.PreparePackage", "Game.PreparingPackage", "Game.CancelPackagePreparation",
            "Game.PackageReady", "Game.PackageLaunched", "Game.PackagePrepareCancelled",
            "Game.PackageMaterializationDisabled", "Game.PackagePrepareFailed", "Game.PackageCacheMissing",
            "Game.PackageFilesMissingRepair",
        ];
        var pl = AppLocale("pl-PL");
        var en = AppLocale("en");
        foreach (var key in keys)
        {
            Assert.True(pl.TryGetValue(key, out var polish), $"missing pl-PL key {key}");
            Assert.True(en.TryGetValue(key, out var english), $"missing en key {key}");
            Assert.False(string.IsNullOrWhiteSpace(polish));
            Assert.False(string.IsNullOrWhiteSpace(english));
            foreach (var value in new[] { polish, english })
            {
                Assert.DoesNotContain("materializ", value, StringComparison.OrdinalIgnoreCase);
                Assert.DoesNotContain("reflink", value, StringComparison.OrdinalIgnoreCase);
                Assert.DoesNotContain("CoW", value, StringComparison.OrdinalIgnoreCase);
            }
        }
        Assert.Equal("Paczka gotowa do grania.", pl["Game.PackageReady"]);
        Assert.Equal("Package ready to play.", en["Game.PackageReady"]);
        // Two different events, two different sentences: a cancelled run is not a disabled feature.
        Assert.NotEqual(pl["Game.PackagePrepareCancelled"], pl["Game.PackageMaterializationDisabled"]);
        Assert.NotEqual(en["Game.PackagePrepareCancelled"], en["Game.PackageMaterializationDisabled"]);
    }

    // PAK-146 E: a package folder without the game executable is never rebuilt. The folder also
    // holds .phaket-home (the once-seeded saves) and the user's mods; a materialization would swap
    // the whole tree out. Nothing is written, and the page says so in both languages.
    [Fact]
    public async Task ExistingTreeWithoutExecutable_IsNeverMaterializedAndKeepsModsAndSaves()
    {
        var cache = Cache("cache-no-exe");
        AddPackage("server-a", "Serwer A", cache);
        var target = Target("server-a");
        var mod = Path.Combine(target, "BepInEx", "plugins", "TownOfUs.dll");
        var saved = Path.Combine(target, SavesIsolationPlanner.HomeDirectoryName, "config", "playerPrefs");
        WriteSavedTree(target, mod, saved);
        var vm = Vm(Item());
        vm.SelectedPackage = Package(vm, "server-a");
        var materializations = 0;
        vm.MaterializerOverride = (_, _, _, _) => { materializations++; return Task.FromResult<IReadOnlyList<string>>([]); };
        var steamCalls = SteamLaunchGuard.RequestedUris.Count;

        Assert.False(vm.SelectedPackageIsReady);
        Assert.True(vm.CanPreparePackage);
        Assert.Equal(LocalizationService.Instance["Game.PackageFilesMissingRepair"], vm.PackageStateText);

        await Run(vm.PreparePackageCommand);
        Assert.Equal(0, materializations);
        Assert.Equal(LocalizationService.Instance["Game.PackageFilesMissingRepair"], vm.StatusMessage);
        Assert.False(Directory.Exists(target + PackageMaterializer.PartialSuffix));
        AssertTreeKept(mod, saved, target);

        await Run(vm.PlayCommand);
        Assert.Equal(0, materializations);
        Assert.Null(vm.LastLaunch);
        Assert.Equal(steamCalls, SteamLaunchGuard.RequestedUris.Count);
        Assert.Equal(LocalizationService.Instance["Game.PackageFilesMissingRepair"], vm.StatusMessage);
        Assert.False(vm.IsPreparingPackage);
        AssertTreeKept(mod, saved, target);
    }

    // No cached base files at all: also refused, and nothing is removed from the folder.
    [Fact]
    public async Task PackageWithoutCacheAndExistingTree_IsRefusedWithoutTouchingTheFolder()
    {
        AddPackage("server-a", "Serwer A", cache: null!); // the entry is never read: the folder exists
        var target = Target("server-a");
        var mod = Path.Combine(target, "BepInEx", "plugins", "TownOfUs.dll");
        var saved = Path.Combine(target, SavesIsolationPlanner.HomeDirectoryName, "config", "playerPrefs");
        WriteSavedTree(target, mod, saved);
        var vm = Vm(Item());
        vm.SelectedPackage = Package(vm, "server-a");
        var materializations = 0;
        vm.MaterializerOverride = (_, _, _, _) => { materializations++; return Task.FromResult<IReadOnlyList<string>>([]); };

        await Run(vm.PreparePackageCommand);

        Assert.Equal(0, materializations);
        Assert.Equal(LocalizationService.Instance["Game.PackageFilesMissing"], vm.StatusMessage);
        AssertTreeKept(mod, saved, target);
    }

    // PAK-146 E: a package of a Windows-only game on Linux is not started as the exe (that needs
    // Proton) and never falls through to vanilla. Adding a shortcut is refused with one line; one
    // that existed already stays removable. Vanilla still goes through Steam, and the module guard
    // records that request while the command's own seam hands the result back.
    [AvaloniaFact]
    public async Task WindowsOnlyPackageOnLinux_RefusesDirectStartAndKeepsVanillaOnSteam()
    {
        var cache = Cache("cache-windows-only");
        AddPackage("server-a", "Serwer A", cache);
        var vm = Vm(Item(platforms: ["windows"]));
        vm.HostOs = "linux";
        var overrideCalls = 0;
        // Counts the vanilla Steam request and hands the result back, so nothing is started twice.
        vm.LaunchShortcutOverride = (_, _, _) => { overrideCalls++; return new LaunchOutcome(true, false, true); };
        var steamCalls = SteamLaunchGuard.RequestedUris.Count;
        vm.SelectedPackage = Package(vm, "server-a");

        Assert.False(vm.CanAddSteamShortcut);

        // The package: said once in friendly words, and "Graj" starts neither the exe nor Steam.
        Assert.Equal(LocalizationService.Instance["Game.WindowsOnly"], vm.PackageStateText);
        await Run(vm.PlayCommand);
        Assert.Null(vm.LastLaunch);
        Assert.Equal(steamCalls, SteamLaunchGuard.RequestedUris.Count);
        Assert.False(Directory.Exists(Target("server-a")));
        Assert.Null(vm.Launch.Tracked("945360"));

        // The add is refused with one friendly line, and nothing is written to Steam.
        vm.SteamRoots = [SteamHome()]; // a Steam profile exists, so the refusal is the one under test
        vm.SteamHome = Path.Combine(root, "steam-home");
        Assert.False(vm.CanAddSteamShortcut);
        vm.ToggleSteamShortcutCommand.Execute(null);
        Assert.False(vm.IsSteamConsentOpen);
        Assert.Equal(LocalizationService.Instance["Game.WindowsOnly"], vm.StatusMessage);
        Assert.False(vm.HasSteamShortcut);
        Assert.Equal(steamCalls, SteamLaunchGuard.RequestedUris.Count); // nothing was started

        // Vanilla goes through Steam exactly as for a native game — the verified Proton runner.
        vm.SelectedPackage = vm.PackageChoices[0];
        Assert.True(vm.SelectedPackage!.IsVanilla);
        Assert.Equal("", vm.PackageStateText);
        Assert.True(vm.PlayCommand.CanExecute(null));
        await Run(vm.PlayCommand);
        // Vanilla went through the Steam path, not through the package's executable.
        Assert.True(vm.LastLaunch is { Started: true }, vm.LastLaunch?.Failure);
        Assert.Equal(1, overrideCalls);
        Assert.Equal(LocalizationService.Instance["Game.Launched"], vm.StatusMessage);

        // Removing an existing shortcut is never blocked: a refused game may still sit in Steam.
        vm.SelectedPackage = Package(vm, "server-a");
        WriteOurs(vm.SelectedPackage);
        vm.RefreshSteamShortcut();
        Assert.True(vm.HasSteamShortcut);
        Assert.True(vm.CanAddSteamShortcut); // the entry exists, so its removal must stay possible
        vm.ToggleSteamShortcutCommand.Execute(null);
        Assert.True(vm.SteamConsentCardVisible);
        Assert.True(vm.SteamRemoveMode);
        await Run(vm.ConfirmSteamShortcutCommand);
        Assert.False(vm.HasSteamShortcut);
        // The restart note depends on whether a real Steam runs here; the outcome is the removal.
        Assert.StartsWith(LocalizationService.Instance["SteamShortcut.Removed"], vm.StatusMessage);
    }

    // The refusal is only about the pair: a game this host really runs goes through Steam for
    // vanilla and starts its own prepared package directly, as before.
    [AvaloniaFact]
    public async Task NativeGame_StillLaunchesVanillaAndPackage()
    {
        var host = OperatingSystem.IsWindows() ? "windows" : "linux";
        var vm = Vm(Item(platforms: [host]));
        vm.HostOs = host;
        var vanillaRequests = 0;
        var steamCalls = SteamLaunchGuard.RequestedUris.Count;
        vm.LaunchShortcutOverride = (_, _, _) => { vanillaRequests++; return new LaunchOutcome(true, false, true); };

        Assert.Equal("", vm.PackageStateText);
        Assert.True(vm.PlayCommand.CanExecute(null));
        Assert.True(vm.CanAddSteamShortcut); // a native game can still be added to Steam
        await Run(vm.PlayCommand);
        Assert.True(vm.LastLaunch is { Started: true }, vm.LastLaunch?.Failure);
        Assert.Equal(LocalizationService.Instance["Game.Launched"], vm.StatusMessage);
        Assert.Equal(1, vanillaRequests);

        AddPackage("server-a", "Serwer A", Cache("cache-native"));
        vm.LoadPackages();
        vm.SelectedPackage = Package(vm, "server-a");
        Assert.False(vm.SelectedPackageIsReady);
        // The package builds beside the game and starts directly; vanilla above is unaffected.
        await Run(vm.PreparePackageCommand);
        Assert.True(vm.SelectedPackageIsReady);
        Assert.Equal(LocalizationService.Instance["Game.PackageReady"], vm.StatusMessage);
        Assert.True(File.Exists(Path.Combine(Target("server-a"), "Among Us.exe")));
        try
        {
            vm.HelperArguments = OperatingSystem.IsWindows() ? "-n 30 127.0.0.1" : "";
            await Run(vm.PlayCommand);
            Assert.True(vm.LastLaunch is { Started: true }, vm.LastLaunch?.Failure);
            Assert.Equal(LocalizationService.Instance["Game.PackageLaunched"], vm.StatusMessage);
        }
        finally { StopFixtures(); }
        Assert.Equal(1, vanillaRequests);
        Assert.Equal(steamCalls, SteamLaunchGuard.RequestedUris.Count);
    }

    // A fixture Steam that looks installed: the toggle asks only where there is a profile to write.
    private string SteamHome()
    {
        var home = Path.Combine(root, "steam-home");
        var user = Path.Combine(home, "userdata", "555");
        Directory.CreateDirectory(Path.Combine(user, "config"));
        Directory.CreateDirectory(Path.Combine(home, "steamapps"));
        return home;
    }

    // The entry Phaket itself writes for this game, in the file Steam reads: what the removal
    // has to find again and take away - nothing here is a real launch.
    private void WriteOurs(GamePackageChoice package)
    {
        var path = SteamShortcutService.ShortcutsPath(Path.GetFullPath(Path.Combine(root, "steam-home")), "555");
        var rootNode = File.Exists(path) ? SteamShortcutsFile.Parse(File.ReadAllBytes(path)) : new BinaryVdfNode();
        if (rootNode.GetNode(SteamShortcutsFile.RootKey) is null)
            rootNode.Members.Add(new BinaryVdfMember { Kind = BinaryVdfKind.Dictionary, Key = SteamShortcutsFile.RootKey, Node = new BinaryVdfNode() });
        var entry = SteamShortcutsFile.CreateEntry("Among Us", Path.Combine(package.Root, "Among Us.exe"), package.Root, "");
        SteamShortcutsFile.TagPhaket(entry);
        SteamShortcutsFile.Upsert(rootNode, entry);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllBytes(path, BinaryVdf.Write(rootNode));
    }

    // A tree as a previous run left it: mods, the once-seeded .phaket-home, no game executable.
    private static void WriteSavedTree(string target, string mod, string saved)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(mod)!);
        Directory.CreateDirectory(Path.GetDirectoryName(saved)!);
        File.WriteAllText(mod, "mod");
        File.WriteAllText(saved, "progress");
    }

    private static void AssertTreeKept(string mod, string saved, string target)
    {
        Assert.Equal("mod", File.ReadAllText(mod));
        Assert.Equal("progress", File.ReadAllText(saved));
        Assert.False(File.Exists(Path.Combine(target, "Among Us.exe")));
    }

    // PAK-146 E: the page at the target size with a broken package, so the words fit the card.
    [AvaloniaFact]
    public void RendersBrokenPackageNoticeAt1280x800()
    {
        var cache = Cache("cache-render-broken");
        AddPackage("server-a", "Serwer A", cache);
        var target = Target("server-a");
        WriteSavedTree(target, Path.Combine(target, "BepInEx", "plugins", "TownOfUs.dll"),
            Path.Combine(target, SavesIsolationPlanner.HomeDirectoryName, "config", "playerPrefs"));
        var vm = Vm(Item());
        vm.SelectedPackage = Package(vm, "server-a");
        var window = new Window { Width = 1280, Height = 800, Content = new Phaket.Views.GameView { DataContext = vm } };
        window.Show();
        try
        {
            Dispatcher.UIThread.RunJobs();
            Assert.False(string.IsNullOrWhiteSpace(vm.PackageStateText));
            Assert.True(vm.PlayCommand.CanExecute(null)); // "Graj" is never disabled by the notice
            var notice = window.GetVisualDescendants().OfType<TextBlock>()
                .Single(t => t.Text == vm.PackageStateText);
            Assert.True(notice.IsEffectivelyVisible);
            Assert.False(notice.Bounds.Width > window.Bounds.Width - 60, "the notice overflows the page");
            // It sits in the installation card, above the actions row, not cut off at the card edge.
            Assert.True(notice.Bounds.Height is > 0 and < 200);
            RenderArtifacts.Save(window, "pak146-package-broken-1280x800.png");
        }
        finally { window.Close(); }
    }

    [Fact]
    public void SteamShortcutCleanup_RemovesLegacyAppIdAndMissingDirectoryIsHarmless()
    {
        var directory = Path.Combine(appData, "steam-shortcuts");
        Directory.CreateDirectory(directory);
        var legacy = Path.Combine(directory, "among-us.appid");
        var other = Path.Combine(directory, "keep.txt");
        File.WriteAllText(legacy, "945360");
        File.WriteAllText(other, "keep");

        SteamShortcutCleanup.RemoveLegacyAppIds(appData);
        Assert.False(File.Exists(legacy));
        Assert.True(File.Exists(other));
        Assert.True(Directory.Exists(directory));

        File.Delete(other);
        SteamShortcutCleanup.RemoveLegacyAppIds(appData);
        Assert.False(Directory.Exists(directory));
        SteamShortcutCleanup.RemoveLegacyAppIds(appData);
    }

    // What the page says when materialization is disabled: Core's own message, never the
    // cancellation notice. Read through the app's own localizer, so the assertion sees exactly
    // what LocalizedMessage hands the page.
    private static string CoreRefusal => CoreRefusalIn(LocalizationService.Instance.CurrentLanguage);

    private static string CoreRefusalIn(string language) =>
        Phaket.Core.Omrl.ErrorMessages.Format(Phaket.Core.Omrl.ErrorCodes.ArtifactMissing, language);

    // Every directory under a fixture root, sorted: a refusal must not create one.
    private static string[] TreeListing(string directory) =>
        Directory.Exists(directory)
            ? Directory.GetDirectories(directory, "*", SearchOption.AllDirectories).Order(StringComparer.Ordinal).ToArray()
            : [];

    private static Dictionary<string, string> AppLocale(string language)
    {
        using var stream = typeof(GameViewModel).Assembly.GetManifestResourceStream(
            $"Phaket.Assets.i18n.{language}.json")!;
        return System.Text.Json.JsonSerializer.Deserialize<Dictionary<string, string>>(stream)!;
    }

    public void Dispose()
    {
        StopFixtures();
        foreach (var directory in new[] { root, appData })
        {
            try { if (Directory.Exists(directory)) Directory.Delete(directory, true); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        }
    }

    // Live run 2026-11-30: the chosen package fell back to vanilla after every restart, and a
    // sandbox test folder (mod files only) was offered as a playable package.
    [AvaloniaFact]
    public void The_chosen_package_survives_a_restart_and_a_sandbox_is_never_a_package()
    {
        var item = Item();
        AddPackage("kept", "Kept pack", Cache("kept-cache"));
        var sandbox = Path.Combine(root, "phaket-install-x");
        Directory.CreateDirectory(Path.Combine(sandbox, "game"));
        new InstallRegistry(Path.Combine(appData, "installs.json")).Add(new InstalledRecipe(
            "sandboxed", "1", "among-us", "steam", Path.Combine(sandbox, "game"), Path.Combine(sandbox, "profile"),
            Path.Combine(sandbox, "staging"), Path.Combine(root, "state", "sandboxed"), sandbox, DateTimeOffset.UnixEpoch, "Owner-Loader", "1"));
        var file = Path.Combine(appData, "package-choice.json");

        var first = Vm(item, new PackageSessionState(file));
        first.LoadPackages();
        Assert.DoesNotContain(first.PackageChoices, choice => choice.Key.StartsWith("sandbox:", StringComparison.Ordinal));
        first.SelectPackageCommand.Execute(Package(first, "kept"));

        var afterRestart = Vm(item, new PackageSessionState(file));
        afterRestart.LoadPackages();
        Assert.Equal("package:kept", afterRestart.SelectedPackage?.Key);
    }
}
