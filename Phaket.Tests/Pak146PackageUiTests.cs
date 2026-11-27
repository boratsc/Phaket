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

    private GameCatalogItem Item(bool shared = false)
    {
        Directory.CreateDirectory(VanillaRoot);
        if (!File.Exists(Path.Combine(VanillaRoot, "Among Us.exe")))
            File.WriteAllText(Path.Combine(VanillaRoot, "Among Us.exe"), "fixture");
        var item = new GameCatalogItem(Definition(shared), "", "");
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
            Assert.True(Directory.Exists(target));
            Assert.True(File.Exists(Path.Combine(target, "Among Us.exe")));
            Assert.False(Directory.Exists(target + PackageMaterializer.PartialSuffix));
            Assert.Equal(target, vm.LaunchRoot);
            Assert.True(vm.LastLaunch is { Started: true, Tracked: true }, vm.LastLaunch?.Failure);
            Assert.Equal(LocalizationService.Instance["Game.PackageLaunched"], vm.StatusMessage);
            Assert.Equal(steamCalls, SteamLaunchGuard.RequestedUris.Count);
            if (!OperatingSystem.IsWindows())
            {
                var seen = await WaitForFile(Path.Combine(target, "launch-env.txt"));
                var home = Path.Combine(target, SavesIsolationPlanner.HomeDirectoryName, "config");
                Assert.Contains($"PWD={target}", seen);
                Assert.Contains($"HOME={home}", seen);
                Assert.Contains($"XDG_CONFIG_HOME={home}", seen);
            }
        }
        finally { StopFixtures(); }
    }

    [AvaloniaFact]
    public async Task DiskFull_ShowsMessageAndNeverFallsBackToVanilla()
    {
        var cache = Cache("cache-full");
        AddPackage("server-a", "Serwer A", cache);
        var vm = Vm(Item());
        vm.SelectedPackage = Package(vm, "server-a");
        var error = new PhaketException(ErrorCodes.DiskFull, ("requiredMb", "2048"), ("path", Target("server-a")));
        vm.MaterializerOverride = (_, _, _, _) => throw error;
        var steamCalls = SteamLaunchGuard.RequestedUris.Count;

        await Run(vm.PlayCommand);

        Assert.Equal(error.LocalizedMessage(LocalizationService.Instance.CurrentLanguage), vm.StatusMessage);
        Assert.False(Directory.Exists(Target("server-a")));
        Assert.Null(vm.LastLaunch);
        Assert.Equal(steamCalls, SteamLaunchGuard.RequestedUris.Count);
        Assert.False(vm.IsPreparingPackage);
        Assert.Equal(0, vm.PackageProgress);
    }

    [AvaloniaFact]
    public async Task Cancellation_ShowsMessageAndLeavesNoPartialTree()
    {
        var cache = Cache("cache-cancel");
        AddPackage("server-a", "Serwer A", cache);
        var vm = Vm(Item());
        vm.SelectedPackage = Package(vm, "server-a");
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        vm.MaterializerOverride = (from, to, progress, ct) =>
            PackageMaterializer.MaterializeAsync(from, to, progress, new BlockingCloner(entered, ct), ct);

        var preparing = vm.PreparePackageCommand.ExecuteAsync(null);
        var deadline = DateTime.UtcNow.AddSeconds(10);
        while (!entered.Task.IsCompleted && DateTime.UtcNow < deadline)
        {
            Dispatcher.UIThread.RunJobs();
            await Task.Delay(5);
        }
        Dispatcher.UIThread.RunJobs();
        Assert.True(entered.Task.IsCompleted, "materializer did not start");
        Assert.True(vm.IsPreparingPackage);
        vm.CancelPackagePreparationCommand.Execute(null);
        await preparing;

        Assert.Equal(LocalizationService.Instance["Game.PackagePrepareCancelled"], vm.StatusMessage);
        Assert.False(Directory.Exists(Target("server-a")));
        Assert.False(Directory.Exists(Target("server-a") + PackageMaterializer.PartialSuffix));
        Assert.False(vm.IsPreparingPackage);
        Assert.Equal(0, vm.PackageProgress);
        Assert.Equal("", vm.PackageProgressText);
        Assert.True(vm.CanPreparePackage);
    }

    [AvaloniaFact]
    public async Task Retry_RecoversPartialOldAndCompletes()
    {
        var cache = Cache("cache-retry");
        AddPackage("server-a", "Serwer A", cache);
        var vm = Vm(Item());
        vm.SelectedPackage = Package(vm, "server-a");
        var orphan = Target("server-a") + PackageMaterializer.OrphanSuffix + "killed";
        vm.MaterializerOverride = (_, _, _, _) =>
        {
            Directory.CreateDirectory(orphan);
            File.WriteAllText(Path.Combine(orphan, "old.txt"), "previous package");
            throw new IOException("simulated killed promotion");
        };

        await Run(vm.PreparePackageCommand);
        Assert.Equal(LocalizationService.Instance["Game.PackagePrepareFailed"], vm.StatusMessage);
        Assert.True(Directory.Exists(orphan));

        vm.MaterializerOverride = null;
        await Run(vm.PreparePackageCommand);

        Assert.Equal(LocalizationService.Instance["Game.PackageReady"], vm.StatusMessage);
        Assert.True(File.Exists(Path.Combine(Target("server-a"), "Among Us.exe")));
        Assert.False(Directory.Exists(orphan));
        Assert.False(Directory.Exists(Target("server-a") + PackageMaterializer.PartialSuffix));
        Assert.True(vm.SelectedPackageIsReady);
    }

    [AvaloniaFact]
    public async Task BlockedByParallelPolicy_ShowsReason()
    {
        var cache = Cache("cache-blocked");
        AddPackage("server-a", "Serwer A", cache);
        var target = Target("server-a");
        await PackageMaterializer.MaterializeAsync(cache, target, null, PackageMaterializer.DefaultCloner(), TestContext.Current.CancellationToken);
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
            "Game.PackagePrepareFailed", "Game.PackageCacheMissing",
        ];
        var pl = Locale("pl-PL");
        var en = Locale("en");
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

    private static Dictionary<string, string> Locale(string language)
    {
        using var stream = typeof(GameViewModel).Assembly.GetManifestResourceStream(
            $"Phaket.Assets.i18n.{language}.json")!;
        return System.Text.Json.JsonSerializer.Deserialize<Dictionary<string, string>>(stream)!;
    }

    private sealed class BlockingCloner(TaskCompletionSource entered, CancellationToken ct) : IFileCloner
    {
        public bool Probe(string directory) => true;
        public bool TryClone(string source, string destination)
        {
            entered.TrySetResult();
            ct.WaitHandle.WaitOne();
            ct.ThrowIfCancellationRequested();
            return false;
        }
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
}
