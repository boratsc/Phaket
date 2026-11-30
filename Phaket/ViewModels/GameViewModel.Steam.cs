using CommunityToolkit.Mvvm.ComponentModel;
using Phaket.Core.Execution;
using CommunityToolkit.Mvvm.Input;
using Phaket.Core.Accounts;
using Phaket.Core.Launch;
using Phaket.Core.Platforms;
using Phaket.Core.Omrl;
using Phaket.Core.Platforms.SteamShortcuts;
using Phaket.Services;

namespace Phaket.ViewModels;

// PAK-145/146-B: the Steam question and the "play" path of the game page, kept out of the main
// file. Nothing is written without the user's yes, and every result is said in plain words.
public partial class GameViewModel
{
    // Seams for tests: the real service and roots in the app; a fixture Steam for a test.
    internal SteamShortcutService? SteamShortcuts { get; set; }
    internal string? SteamHome { get; set; }
    internal string HostOs { get; set; } = OperatingSystem.IsWindows() ? "windows" : "linux";

    // Seams for tests: a fixture game that is not really its MainExecutable passes its own
    // arguments (on Windows the game is a shell script), and LastLaunch keeps the diagnostic of
    // the last attempt, which LaunchOutcome.Failed alone cannot (it is one shared instance).
    internal string? HelperArguments { get; set; }
    internal LaunchOutcome? LastLaunch { get; private set; }

    // PAK-146 E: no play path of ours runs a Windows-only package directly. The precondition is
    // the pair (definition.Platforms, HostOs): a package of such a game started here needs Proton,
    // which the game page has no verified path for, so it is not started directly. Vanilla always
    // goes through Steam, which already runs Windows-only games with Proton, so it is untouched.
    // Tests replace only the launcher seam (all arguments, as the launcher reads them).
    internal Func<string?, string?, string?, LaunchOutcome>? LaunchShortcutOverride { get; set; }

    // Vanilla uses the detected store folder (and Steam's store id); a selected package uses its
    // own prepared tree. The selector is per game page, so the choice lasts for this session.
    // A package that is not ready has no launch target at all: its folder may exist without the
    // game file (PAK-146 E) and "Graj" must not fall back to vanilla through an empty root.
    internal string LaunchRoot => SelectedPackage is { IsVanilla: false } package
        ? package.Root
        : Game.SelectedInstallation?.RootPath ?? "";
    internal string? PackageLaunchRoot => PackageReady(SelectedPackage!) ? LaunchRoot : null;

    private string LaunchExe => Path.Combine(LaunchRoot, Game.Definition.MainExecutable ?? "");

    // How a package tree starts on this OS: through the loader's own start script when the tree
    // has it (BepInEx on Linux preloads its doorstop there), else the game's binary for this OS.
    internal (string Executable, string? Arguments) PackageStart(string root)
    {
        if (Game.Definition.LoaderLaunchers?.GetValueOrDefault(HostOs) is { } script
            && File.Exists(Path.Combine(root, script)) && HelperArguments is null && HostOs != "windows")
            return ("/bin/sh", "\"" + Path.Combine(root, script).Replace("\"", "\\\"", StringComparison.Ordinal) + "\"");
        var exe = Game.Definition.ExecutableFor(HostOs) is { } native && File.Exists(Path.Combine(root, native))
            ? native : Game.Definition.MainExecutable ?? "";
        return (Path.Combine(root, exe), null);
    }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(SteamToggleLabel))]
    private bool hasSteamShortcut;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsSteamConsentOpen), nameof(ShowSteamRestart), nameof(SteamConsentText), nameof(SteamConsentYes), nameof(SteamConfirmHeader))]
    private bool steamRemoveMode;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(SteamConsentCardVisible), nameof(ShowSteamRestart), nameof(SteamConsentText), nameof(SteamConsentYes))]
    private bool isSteamConsentOpen;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(SteamConsentCardVisible), nameof(ShowSteamRestart))]
    private bool isSteamBusy;

    [ObservableProperty] private bool isBusy;
    [ObservableProperty] private bool isPreparingSaves;
    [ObservableProperty] private bool isSavesSharedNoticeVisible;

    // The card is visible while the question is open and nothing is being written yet.
    public bool SteamConsentCardVisible => IsSteamConsentOpen && !IsSteamBusy;
    // Steam reads its shortcut file at start, so a pass writes nothing we could see: restart.
    public bool ShowSteamRestart => SteamConsentCardVisible && SteamService.IsSteamRunning;
    public string SteamConfirmHeader => Loc[SteamRemoveMode ? "SteamShortcut.RemoveHeader" : "SteamShortcut.AddHeader"];
    public string SteamConsentText => Loc[SteamRemoveMode ? "SteamShortcut.RemoveConsent" : "SteamShortcut.AddConsent"];
    public string SteamConsentYes => Loc[SteamRemoveMode ? "SteamShortcut.Remove" : "SteamShortcut.Add"];
    public string SteamToggleLabel => Loc[HasSteamShortcut ? "SteamShortcut.Remove" : "SteamShortcut.Add"];

    private static LocalizationService Loc => LocalizationService.Instance;

    private SteamShortcutService SteamService => SteamShortcuts ??= new SteamShortcutService();

    // The one Steam profile Phaket writes to: the user's pick when it exists, otherwise the
    // first. No Steam installed means there is nothing to toggle.
    private (string Root, string User)? SteamTarget()
    {
        var home = SteamHome ?? Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        var root = (SteamRoots ?? SteamShortcutService.FindSteamRoots(HostOs, home)).FirstOrDefault();
        var user = root is null ? null : SteamShortcutService.DefaultUser(root, SteamUser);
        return root is null || user is null ? null : (root, user);
    }

    // Steam's list carries ids only; the service's phaket-tagged listing is the source of truth
    // (it parses the same file the same way). Of those entries the page keeps the one it wrote
    // for this game — the exe Phaket computed for it — so the toggle never claims another entry.
    private bool InSteam() => ShortcutAppId() != 0;

    // The phaket-tagged shortcuts.vdf entry is the only source of truth. The old
    // steam-shortcuts/<slug>.appid sidecar could be stale and is never read.
    private int ShortcutAppId()
    {
        try
        {
            if (SteamTarget() is not { } target) return 0;
            var path = SteamShortcutService.ShortcutsPath(Path.GetFullPath(target.Root), target.User);
            var ours = SteamService.ListPhaketShortcuts(target.Root, target.User).Select(result => result.AppId).ToHashSet();
            if (ours.Count == 0) return 0;
            var exe = CraftedEntry().GetString("Exe");
            return SteamShortcutsFile.Entries(SteamShortcutsFile.Parse(File.ReadAllBytes(path)))
                .Where(entry => ours.Contains(entry.GetInt32("appid")) && entry.GetString("Exe") == exe)
                .Select(entry => entry.GetInt32("appid"))
                .FirstOrDefault();
        }
        catch (Exception e) when (e is PhaketException or FormatException or ArgumentException or IOException)
        {
            // Includes STEAM_SHORTCUTS_CORRUPT: nothing was written, the words are the service's.
            StatusMessage = e is PhaketException phaket ? phaket.LocalizedMessage(Loc.CurrentLanguage) : Loc["SteamShortcut.Failed"];
            return 0;
        }
    }

    // The entry AddShortcutAsync builds for this game (same ids, same fields), used read-only to
    // know which exe is ours; nothing is applied from it.
    private BinaryVdfNode CraftedEntry() =>
        SteamShortcutsFile.CreateEntry(Game.Title, LaunchExe, LaunchRoot, "");

    // Called when the page opens and after every change: the toggle depends on it.
    public void RefreshSteamShortcut()
    {
        if (!Game.IsInstalled) { HasSteamShortcut = false; return; }
        HasSteamShortcut = InSteam();
    }

    // Step 1: ask. Nothing is written until the yes, and asking stays available everywhere:
    // an existing shortcut must still be removable where the game would not run. Only the add
    // is refused for a Windows-only package on this host (fail closed), with the page's words.
    [RelayCommand]
    private void ToggleSteamShortcut()
    {
        if (SteamTarget() is null) { StatusMessage = Loc["Game.NoSteam"]; return; }
        SteamRemoveMode = HasSteamShortcut;
        if (!SteamRemoveMode && !CanAddSteamShortcut)
        {
            StatusMessage = Loc["Game.WindowsOnly"];
            return;
        }
        IsSteamConsentOpen = true;
        StatusMessage = "";
    }

    // Closing the question is "no": nothing was written, so nothing is announced.
    [RelayCommand]
    private void CancelSteamShortcut() => IsSteamConsentOpen = false;

    // Step 2: the only write into Steam's folder, and always with consent: true.
    [RelayCommand]
    private async Task ConfirmSteamShortcutAsync()
    {
        if (!IsSteamConsentOpen || SteamTarget() is not { } target) return;
        var remove = SteamRemoveMode;
        IsSteamConsentOpen = false;
        IsSteamBusy = true;
        try
        {
            // The shortcut starts the game as it is (the managed folder when Phaket has one),
            // with no arguments: a plain double-click works, Steam only adds its overlay.
            var result = remove
                ? await SteamService.RemoveShortcutAsync(target.Root, target.User, null, SteamShortcutsFile.Quote(LaunchExe), consent: true)
                : await SteamService.AddShortcutAsync(target.Root, target.User,
                    new SteamShortcut(Game.Title, LaunchExe, LaunchRoot, "", CoverJpg(), null, null), consent: true);
            StatusMessage = result switch
            {
                null => Loc["SteamShortcut.NotFound"],
                { SteamRunning: true } => Loc[remove ? "SteamShortcut.RemovedRestartSteam" : "SteamShortcut.AddedRestartSteam"],
                _ => Loc[remove ? "SteamShortcut.Removed" : "SteamShortcut.Added"],
            };
        }
        catch (PhaketException e)
        {
            // Includes STEAM_SHORTCUTS_CORRUPT: the user's other shortcuts are untouched.
            StatusMessage = e.LocalizedMessage(Loc.CurrentLanguage);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            System.Diagnostics.Trace.WriteLine($"phaket: Steam shortcut failed: {e}");
            StatusMessage = Loc["SteamShortcut.Failed"];
        }
        finally
        {
            IsSteamBusy = false;
            RefreshSteamShortcut();
        }
    }

    // The game's cover, when it is a real picture: a generated card is not a file, so nothing
    // is sent and Steam draws the title. Hero and logo stay Steam's own.
    private byte[]? CoverJpg()
    {
        try
        {
            if (string.IsNullOrEmpty(Game.Cover) || Avalonia.Platform.AssetLoader.Open(new Uri(Game.Cover)) is not { } stream)
                return null;
            using var memory = new MemoryStream();
            using (stream) stream.CopyTo(memory);
            return memory.ToArray();
        }
        catch (Exception e) when (e is ArgumentException or IOException or NotSupportedException or InvalidOperationException)
        {
            return null;
        }
    }

    // PAK-163: a game of an Epic installation is started the way the Epic launcher does it: legendary
    // supplies the game's launch arguments with a one-time exchange code (without them the game stops
    // with "Unable to get Epic Account ID"), and a Windows game on Linux runs in Proton via umu-run.
    // Vanilla and a package use the same path; only a package carries the loader's requirements.
    internal bool IsEpicInstallation => Game.SelectedInstallation?.Store == "epic";
    internal Func<string, string, CancellationToken, Task<LegendaryLaunch>>? EpicLaunchOverride { get; set; }
    internal string? UmuRunPath { get; set; }
    internal string? ProtonPath { get; set; }

    private async Task<LaunchOutcome> LaunchEpicAsync(string root, bool modded, IReadOnlyDictionary<string, string>? environment,
        bool savesShared, ParallelLaunchContext parallelLaunch)
    {
        var appName = Game.Definition.StoreIds?.GetValueOrDefault("epic");
        if (string.IsNullOrEmpty(appName)) return LaunchOutcome.Failed with { Failure = "no Epic app id in the game definition" };
        // Under Proton the game's saves live in its own Wine prefix (one per package, one for vanilla), so
        // the HOME/XDG redirect of the native model is neither needed nor safe: umu would fetch its
        // whole runtime into it. On Windows the redirect applies as for any package.
        if (HostOs != "windows") { environment = null; savesShared = false; }
        var launch = EpicLaunchOverride is { } over
            ? await over(appName, root, CancellationToken.None)
            : await new LegendaryInstallAdapter(LegendaryTokenProvider.From(new EpicAccountService())).PrepareLaunchAsync(appName, root);
        IReadOnlyDictionary<string, string> env = environment ?? new Dictionary<string, string>();
        IReadOnlyList<string> extra = [];
        if (modded) (env, extra) = Merge(env, EpicGameStart.LoaderRequirements(Game.Definition, HostOs, root));
        var home = SteamHome ?? Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        var start = EpicGameStart.For(launch, HostOs, Path.Combine(Phaket.Core.AppPaths.Data, "wine-prefixes", Game.Definition.Slug + (modded ? "-" + Path.GetFileName(root) : "")),
            UmuRunPath ?? EpicGameStart.FindOnPath("umu-run"), ProtonPath ?? EpicGameStart.FindProton(home), env, extra);
        return Launch.LaunchExecutable(start.Executable, root, appName, Game.ProfileName, start.Arguments, start.Environment, savesShared, parallelLaunch);
    }

    private static (IReadOnlyDictionary<string, string>, IReadOnlyList<string>) Merge(IReadOnlyDictionary<string, string> env,
        (IReadOnlyDictionary<string, string> Environment, IReadOnlyList<string> Arguments) loader) =>
        (env.Concat(loader.Environment).GroupBy(p => p.Key).ToDictionary(g => g.Key, g => g.Last().Value), loader.Arguments);

    // A package of a game whose binary only ships for other systems (windows on linux) needs
    // Proton. Vanilla is not affected: Steam is the verified runner for it.
    private bool NeedsProton =>
        !string.Equals(HostOs, "windows", StringComparison.Ordinal)
        && Game.Definition.Platforms is { Count: > 0 } systems
        && systems.Contains("windows", StringComparer.Ordinal)
        && !systems.Contains(HostOs, StringComparer.Ordinal);

    // Called when a package is picked: the notice of this page follows the selection.
    private void NotifyLaunchAvailability()
    {
        OnPropertyChanged(nameof(PackageStateText));
    }

    // "Graj": vanilla goes through Steam; a selected package is always started directly from its
    // prepared tree so Phaket can pass the isolated environment. A failed preparation stops here,
    // never with a silent vanilla fallback. A Windows-only package on Linux stops before anything
    // is started: the exe belongs to Proton, which no path here confirms, and the page says so.
    private async Task PlayDirectAsync()
    {
        var epic = IsEpicInstallation;
        if (IsPreparingPackage || (NeedsProton && !epic && SelectedPackage is { IsVanilla: false })) return;
        var package = SelectedPackage is { IsVanilla: false } choice ? choice : null;
        var parallelLaunch = new ParallelLaunchContext(Game.Definition, epic ? "epic" : "steam", HostOs);
        try
        {
            IsBusy = true;
            IsSavesSharedNoticeVisible = false;
            StatusMessage = "";
            // Not materialized (refused, cancelled, failed): the page already says why, and a
            // cancelled package must not claim a launch failure on top of that.
            // Re-checked after the preparation: ready means the plain package tree with the game
            // file. Nothing is launched from a root that is not this package's own (no vanilla
            // fallback, no link to someone else's folder).
            if (package is not null && (!await EnsurePackageReadyAsync(package)
                || PackageReady(package) is false || PackageLaunchRoot is not { } targetRoot)) return;

            var root = PackageLaunchRoot ?? LaunchRoot;
            var plan = new PackageSavesIsolation.Result(SavesIsolationPlanner.Plan(HostOs,
                Game.Definition.SavesIsolationFor(HostOs), null), null);
            if (package is not null)
            {
                // Reuse the PAK-146 B path: seed once, then pass the same redirect environment.
                plan = await Task.Run(() => SavesLaunchPreparation.Prepare(HostOs, Game.Definition, root, ProfileRootFor(root)));
                IsPreparingSaves = plan.Seed?.Status == PackageSavesSeed.SeedStatus.Seeded;
            }

            LaunchOutcome started;
            if (package is not null)
            {
                // A tree built from a DepotDownloader cache may lack the executable bit (PAK-146).
                try { Game.Definition.MarkNativeExecutable(root, HostOs); }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
                if (epic)
                    started = await LaunchEpicAsync(root, true, plan.Isolation.Environment, plan.Isolation.SavesShared, parallelLaunch);
                else
                {
                    var (exe, args) = PackageStart(root);
                    started = Launch.LaunchExecutable(exe, root, Game.SteamAppId, Game.ProfileName,
                        HelperArguments ?? args, plan.Isolation.Environment, plan.Isolation.SavesShared, parallelLaunch);
                }
            }
            else if (epic)
                started = await LaunchEpicAsync(LaunchRoot, false, null, true, parallelLaunch);
            else
            {
                // Vanilla may use the user's Phaket shortcut, but its id always comes from the
                // tagged shortcuts.vdf entry — never from the removed .appid sidecar.
                var shortcutAppId = HasSteamShortcut ? ShortcutAppId() : 0;
                var appId = shortcutAppId != 0 ? shortcutAppId.ToString(System.Globalization.CultureInfo.InvariantCulture) : null;
                started = LaunchShortcutOverride is { } launcher
                    ? launcher(appId, Game.SteamAppId, Game.ProfileName)
                    : Launch.LaunchShortcut(appId, Game.SteamAppId, Game.ProfileName, parallelLaunch);
            }
            LastLaunch = started;
            if (!started.Started)
            {
                StatusMessage = started.BlockedByParallelPolicy
                    ? started.ParallelLaunchReason!.Message(Loc.CurrentLanguage)
                    : Loc["Game.LaunchFailed"];
                return;
            }
            // Saves that cannot be kept beside the game are said once and the game still starts.
            IsSavesSharedNoticeVisible = started.SavesShared;
            StatusMessage = package is null ? Loc[epic ? "Game.LaunchedEpic" : "Game.Launched"] : Loc["Game.PackageLaunched"];
            OnPropertyChanged(nameof(CanStopGame));
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or PhaketException)
        {
            System.Diagnostics.Trace.WriteLine($"phaket: launch failed: {e}");
            StatusMessage = Loc["Game.LaunchFailed"];
        }
        finally
        {
            IsPreparingSaves = false;
            IsBusy = false;
        }
    }


    // Kept for the existing launch/shortcut callers: the selected package is the only managed
    // root. Vanilla never inherits the first registry row by accident.
    internal string? ManagedGameRoot() => SelectedPackage is { IsVanilla: false } package ? package.Root : null;

    // Vanilla saves live in this installation's own profile; only that folder is ever read.
    private string ProfileRootFor(string installationRoot) => Path.Combine(appDataRoot, "profiles", Game.Definition.Slug,
        SavesLaunchPreparation.Hash(installationRoot)[..12]);

    [RelayCommand]
    private void DismissSavesSharedNotice() => IsSavesSharedNoticeVisible = false;
}