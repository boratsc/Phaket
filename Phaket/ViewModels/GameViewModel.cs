using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Phaket.Core.Execution;
using Phaket.Core.Omrl;
using Phaket.Core.Platforms;
using Phaket.Services;
using System.Collections.ObjectModel;

namespace Phaket.ViewModels;

// A supported game shown as a library card / game hub. Cover art always present;
// status reflects real local detection. Technical facts live behind "Szczegóły".
public partial class GameCatalogItem : ViewModelBase
{
    public GameCatalogItem(GameDefinition definition, string cover, string hero)
    {
        Definition = definition;
        this.cover = cover;
        this.hero = hero;
        Installations.CollectionChanged += (_, _) => UpdateAvailability();
    }

    public GameDefinition Definition { get; }
    // Owned games outside Phaket's catalog get downloaded box art later (CoverCache).
    [ObservableProperty, NotifyPropertyChangedFor(nameof(HasCover))] private string cover;
    [ObservableProperty] private string hero;
    public bool HasCover => !string.IsNullOrEmpty(Cover);
    public string Title => Definition.Title?.GetValueOrDefault(LocalizationService.Instance.CurrentLanguage)
        ?? Definition.Title?.GetValueOrDefault("en") ?? Definition.Slug;
    public string SteamAppId => Definition.StoreIds?.GetValueOrDefault("steam") ?? "";
    public bool IsSupported => !Definition.Slug.StartsWith("epic-owned-", StringComparison.Ordinal) && !Definition.Slug.StartsWith("steam-owned-", StringComparison.Ordinal);
    [ObservableProperty] private bool epicOwned;
    [ObservableProperty] private bool steamOwned;
    [ObservableProperty] private string? epicInstallPath;
    public bool EpicInstalled => EpicInstallPath is not null;
    public bool SteamInstalled => Detected is not null && Directory.Exists(Detected.Installation.RootPath);
    public bool CanOpenGame => IsSupported;
    public bool OwnedNotInstalled => (EpicOwned || SteamOwned) && !IsInstalled;
    public bool SupportedOwnedNotInstalled => OwnedNotInstalled && !UnsupportedOwned;
    public bool SteamOwnedNotInstalled => SteamOwned && !SteamInstalled;
    public bool CanInstallSteam => SteamOwnedNotInstalled && IsSupported && !string.IsNullOrWhiteSpace(Definition.MainExecutable);
    public bool ShowSteam => SteamOwned || SteamInstalled;
    public bool EpicOwnedNotInstalled => EpicOwned && !EpicInstalled;
    public bool CanInstallEpic => EpicOwnedNotInstalled && IsSupported && !string.IsNullOrWhiteSpace(Definition.MainExecutable);
    public bool EpicUnsupported => EpicOwned && (!IsSupported || string.IsNullOrWhiteSpace(Definition.MainExecutable));

    // PAK-150: a game owned in two stores is one tile; the player picks whose copy to use.
    // shortcut: the choice lives for the session only; persist it per game if players ask.
    public IReadOnlyList<string> Stores => new[] { ShowSteam ? "steam" : null, EpicOwned || EpicInstalled ? "epic" : null }.OfType<string>().ToArray();
    public bool HasStoreChoice => Stores.Count > 1;
    private string? chosenStore;
    public string? ChosenStore
    {
        get => chosenStore is not null && Stores.Contains(chosenStore) ? chosenStore : SelectedInstallation?.Store ?? Stores.FirstOrDefault();
        set
        {
            chosenStore = value;
            if (AvailableInstallations.FirstOrDefault(i => i.Store == value) is { } copy) SelectedInstallation = copy;
            UpdateAvailability();
        }
    }
    public bool IsSteamChosen => ChosenStore == "steam";
    public bool IsEpicChosen => ChosenStore == "epic";
    private bool ChosenInstalled => ChosenStore switch { "steam" => SteamInstalled, "epic" => EpicInstalled, _ => false };
    public bool ShowPlay => CanOpenGame && (!HasStoreChoice || ChosenInstalled);
    public bool ShowInstallSteam => CanInstallSteam && (!HasStoreChoice || IsSteamChosen);
    public bool ShowInstallEpic => CanInstallEpic && (!HasStoreChoice || IsEpicChosen);

    [CommunityToolkit.Mvvm.Input.RelayCommand]
    private void ChooseStore(string store) => ChosenStore = store;
    public bool UnsupportedOwned => (EpicOwned || SteamOwned) && (!IsSupported || string.IsNullOrWhiteSpace(Definition.MainExecutable));
    public bool NotDetected => !EpicOwned && !SteamOwned && !IsInstalled;

    [ObservableProperty] private SteamInstallation? detected;
    public ObservableCollection<SteamInstallation> Installations { get; } = [];
    public IReadOnlyList<InstallationChoice> AvailableInstallations
    {
        get
        {
            var paths = Installations.AsEnumerable();
            if (Detected is { } detected) paths = paths.Append(detected);
            var choices = paths.Select(i => new InstallationChoice("steam", i.Installation.RootPath, i.Manifest.BuildId))
                .Where(i => Directory.Exists(i.RootPath)).Distinct().ToList();
            if (EpicInstallPath is { } epic && Directory.Exists(epic)) choices.Add(new("epic", epic));
            return choices;
        }
    }
    private InstallationChoice? selectedInstallation;
    public InstallationChoice? SelectedInstallation
    {
        get => AvailableInstallations.FirstOrDefault(i => i == selectedInstallation) ?? AvailableInstallations.FirstOrDefault();
        set
        {
            selectedInstallation = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(RootPath));
            OnPropertyChanged(nameof(IsSelectedSteam));
            OnPropertyChanged(nameof(InstallationArchitecture));
            OnPropertyChanged(nameof(LauncherLabel));
            OnPropertyChanged(nameof(SelectedBuild));
        }
    }
    public bool IsSelectedSteam => SelectedInstallation?.Store == "steam";
    public string LauncherLabel => SelectedInstallation?.Store switch
    {
        "steam" => "Steam",
        "epic" => "Epic Games",
        _ when SteamOwned => "Steam",
        _ when EpicOwned => "Epic Games",
        _ => LocalizationService.Instance["Library.State.NotDetected"]
    };
    public string SelectedBuild => SelectedInstallation?.BuildId ?? "—";
    [ObservableProperty] private string profileName = "";
    // The library's current cover (the hero shows it); set by LibraryViewModel.
    [ObservableProperty] private bool isSelected;
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(PlayerStatusKey), nameof(IsReadyToPlay), nameof(NeedsAttention), nameof(HasMods), nameof(ModsBadgeKey), nameof(ModsBadge))]
    private int modCount;

    // PAK-150: one status a player understands, shown by the sidebar and the library covers.
    // Ready = installed with an active package of mods; amber = something to do before playing.
    public string PlayerStatusKey => UnsupportedOwned ? "Ui.Library.Unsupported"
        : IsInstalled ? (ModCount > 0 ? "Library.Status.Ready" : "Library.Status.NoMods")
        : OwnedNotInstalled ? "Library.Status.Install"
        : "Library.Status.NotFound";
    public bool IsReadyToPlay => IsInstalled && !UnsupportedOwned && ModCount > 0;
    public bool NeedsAttention => !UnsupportedOwned && OwnedNotInstalled;
    public bool HasMods => ModCount > 0;
    // The cover badge: "N modów" with the Polish plural forms, or "Bez modów".
    public string ModsBadgeKey => ModCount == 0 ? "Library.Status.NoMods" : ModCount == 1 ? "Library.ModsBadge.One"
        : ModCount % 10 is >= 2 and <= 4 && ModCount % 100 is < 12 or > 14 ? "Library.ModsBadge.Few" : "Library.ModsBadge.Many";
    public string ModsBadge => ModsText(ModCount);
    internal static string ModsText(int count)
    {
        var key = count == 0 ? "Library.Status.NoMods" : count == 1 ? "Library.ModsBadge.One"
            : count % 10 is >= 2 and <= 4 && count % 100 is < 12 or > 14 ? "Library.ModsBadge.Few" : "Library.ModsBadge.Many";
        return string.Format(LocalizationService.Instance[key], count);
    }
    // PAK-144: true when the modded installation has a version pin recorded.
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(PinLabel))]
    private bool isVersionPinned;
    public string PinLabel => LocalizationService.Instance[IsVersionPinned ? "Pin.Unpin" : "Pin.Pin"];

    public bool IsInstalled => SteamInstalled || EpicInstalled;
    public string StatusKey => IsInstalled ? "Library.State.Moddable" : "Library.State.NotDetected";
    public string Build => Detected?.Manifest.BuildId ?? "—";
    public string RootPath => SelectedInstallation?.RootPath ?? "—";
    public string InstallationArchitecture => SelectedInstallation is { } installation
        ? InstallationArchProbe.Probe(installation.RootPath, Definition) ?? LocalizationService.Instance["Game.ArchitectureUnknown"]
        : LocalizationService.Instance["Game.ArchitectureUnknown"];

    partial void OnDetectedChanged(SteamInstallation? value)
    {
        OnPropertyChanged(nameof(SteamInstalled));
        UpdateAvailability();
        OnPropertyChanged(nameof(Build));
        OnPropertyChanged(nameof(RootPath));
        OnPropertyChanged(nameof(InstallationArchitecture));
    }
    partial void OnEpicOwnedChanged(bool value) => UpdateAvailability();
    partial void OnSteamOwnedChanged(bool value) => UpdateAvailability();
    partial void OnEpicInstallPathChanged(string? value)
    {
        OnPropertyChanged(nameof(EpicInstalled));
        UpdateAvailability();
    }
    private void UpdateAvailability()
    {
        OnPropertyChanged(nameof(AvailableInstallations));
        OnPropertyChanged(nameof(SelectedInstallation));
        OnPropertyChanged(nameof(RootPath));
        OnPropertyChanged(nameof(InstallationArchitecture));
        OnPropertyChanged(nameof(IsSelectedSteam));
        OnPropertyChanged(nameof(LauncherLabel));
        OnPropertyChanged(nameof(SelectedBuild));
        OnPropertyChanged(nameof(CanOpenGame));
        OnPropertyChanged(nameof(IsInstalled));
        OnPropertyChanged(nameof(OwnedNotInstalled));
        OnPropertyChanged(nameof(SupportedOwnedNotInstalled));
        OnPropertyChanged(nameof(SteamOwnedNotInstalled));
        OnPropertyChanged(nameof(CanInstallSteam));
        OnPropertyChanged(nameof(ShowSteam));
        OnPropertyChanged(nameof(EpicOwnedNotInstalled));
        OnPropertyChanged(nameof(CanInstallEpic));
        OnPropertyChanged(nameof(EpicUnsupported));
        OnPropertyChanged(nameof(UnsupportedOwned));
        OnPropertyChanged(nameof(NotDetected));
        OnPropertyChanged(nameof(StatusKey));
        OnPropertyChanged(nameof(PlayerStatusKey));
        OnPropertyChanged(nameof(IsReadyToPlay));
        OnPropertyChanged(nameof(NeedsAttention));
        OnPropertyChanged(nameof(Stores));
        OnPropertyChanged(nameof(HasStoreChoice));
        OnPropertyChanged(nameof(ChosenStore));
        OnPropertyChanged(nameof(IsSteamChosen));
        OnPropertyChanged(nameof(IsEpicChosen));
        OnPropertyChanged(nameof(ShowPlay));
        OnPropertyChanged(nameof(ShowInstallSteam));
        OnPropertyChanged(nameof(ShowInstallEpic));
    }
}

public sealed record InstallationChoice(string Store, string RootPath, string? BuildId = null)
{
    public string Label => $"{(Store == "epic" ? "Epic" : "Steam")} — {RootPath}";
}

public partial class GameViewModel : ViewModelBase
{
    private LaunchService launch = new();
    private readonly ProfileStore store = new();
    private readonly Action back;
    private readonly Action openMods;
    private readonly Action openProfiles;
    private readonly Action openBackup;
    private readonly Action openCompatibility;
    private readonly Action openInstall;
    private readonly Action openBuilds;
    private readonly Action openShare;
    private readonly Action openGraph;
    private readonly Action openReport;
    private readonly string appDataRoot;
    private readonly PackageSessionState? packageSession;
    private string? lastBackup;

    // PAK-150: compatibility and the dependency graph are creator tools (Settings → Creator mode).
    public bool CreatorMode { get; init; }

    // Seams for PAK-145/146-B tests; the app leaves them at their defaults.
    internal IReadOnlyList<string>? SteamRoots { get; set; }
    internal string? SteamUser { get; set; }

    public GameViewModel(GameCatalogItem game, Action back,
        Action? openMods = null, Action? openProfiles = null, Action? openBackup = null,
        Action? openCompatibility = null, Action? openInstall = null, Action? openBuilds = null,
        Action? openShare = null, Action? openGraph = null, Action? openReport = null,
        // Test seam: the app data root the save copies live under.
        string? appDataRoot = null, PackageSessionState? packageSession = null)
    {
        Game = game;
        this.appDataRoot = appDataRoot ?? Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "phaket");
        this.packageSession = packageSession;
        this.back = back;
        this.openMods = openMods ?? (() => { });
        this.openProfiles = openProfiles ?? (() => { });
        this.openBackup = openBackup ?? (() => { });
        this.openCompatibility = openCompatibility ?? (() => { });
        this.openInstall = openInstall ?? (() => { });
        this.openBuilds = openBuilds ?? (() => { });
        this.openShare = openShare ?? (() => { });
        this.openGraph = openGraph ?? (() => { });
        this.openReport = openReport ?? (() => { });
        var profile = store.Active(game.Definition.Slug);
        Game.ProfileName = profile?.Name ?? "";
        Game.ModCount = profile?.Mods.Count(m => m.Enabled) ?? 0;
        // PAK-141: the copies of this game's saves, right where the game's other actions are.
        SaveBackups = SaveBackupsViewModel.ForGame(this.appDataRoot, game.Definition.Slug);
        // PAK-146 D: vanilla is the session default; packages appear only when the registry has one.
        LoadPackages();
        // The Steam question and "play" depend on what is on disk, never on a guess.
        RefreshSteamShortcut();
    }

    // "Your game saves": listed when the section appears (SaveBackupsView), not eagerly.
    public SaveBackupsViewModel SaveBackups { get; }

    public GameCatalogItem Game { get; }
    public string Hero => Game.Hero;
    public string Title => Game.Title;
    public string GameSource => Game.LauncherLabel;

    [ObservableProperty] private string statusMessage = "";
    [ObservableProperty, NotifyPropertyChangedFor(nameof(ShowLaunchOptions))] private LaunchOptionsPlan? pendingPlan;
    [ObservableProperty, NotifyPropertyChangedFor(nameof(ShowLaunchOptions))] private bool canRollback;
    // PAK-150: the launch-options card shows only around a plan or an undo, not as an empty header.
    public bool ShowLaunchOptions => Game.IsSelectedSteam && (PendingPlan is not null || CanRollback);

    public string StatusKey => Game.IsInstalled ? "Game.Ready" : "Game.NotDetected";
    public string StatusHint => Game.IsInstalled ? "Game.ReadyHint" : "Game.NotDetectedHint";
    public string PlanSummary => PendingPlan is null ? ""
        : $"{PendingPlan.Current ?? "(brak)"}  →  {PendingPlan.Proposed}";

    [RelayCommand] private void Back() => back();
    [RelayCommand] private void OpenMods() => openMods();
    [RelayCommand] private void OpenProfiles() => openProfiles();
    [RelayCommand] private void OpenBackup() => openBackup();
    [RelayCommand] private void OpenCompatibility() => openCompatibility();
    [RelayCommand] private void OpenInstall() => openInstall();
    [RelayCommand] private void OpenBuilds() => openBuilds();
    [RelayCommand] private void OpenShare() => openShare();
    [RelayCommand] private void OpenGraph() => openGraph();
    [RelayCommand] private void OpenReport() => openReport();

    [RelayCommand]
    private async Task PlayAsync()
    {
        var loc = LocalizationService.Instance;
        if (!Game.IsInstalled)
        {
            StatusMessage = loc["Game.NotDetectedHint"];
            return;
        }
        if (Game.SelectedInstallation?.Store != "steam")
        {
            StatusMessage = loc["Game.EpicLaunchManual"];
            return;
        }
        // Direct launch of the game's own executable (PAK-146 B): the package's saves, or a
        // clear note that this game shares them. Steam is only the store here.
        await PlayDirectAsync();
    }

    // "Graj" stays enabled for every game: vanilla always goes through Steam (the verified
    // Proton runner); only a Windows-only package is refused, and the page says why (PAK-146 E).

    // PAK-143: "stop" only applies to a process we launched ourselves. Another game
    // started through Steam has no PID on our side, so there is nothing to confirm or stop.
    public bool CanStopGame => PendingStop is null && FindTrackedGame() is not null;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanStopGame))]
    private ProcessRecord? pendingStop;

    // Step 1: ask. Nothing is signalled until ConfirmStop, and the record is re-read so a
    // PID reused by another process can never be confirmed by accident.
    [RelayCommand]
    private void StopGame()
    {
        var loc = LocalizationService.Instance;
        var record = FindTrackedGame();
        if (record is null)
        {
            StatusMessage = loc["Game.StopNotTracked"];
            OnPropertyChanged(nameof(CanStopGame));
            return;
        }
        PendingStop = record;
        StatusMessage = loc["Game.StopConfirm"];
    }

    [RelayCommand]
    private void CancelStop()
    {
        PendingStop = null;
        StatusMessage = "";
    }

    // Step 2: fail-closed. A mismatched or unknown identity is reported, never signalled.
    [RelayCommand]
    private void ConfirmStop()
    {
        if (PendingStop is not { } record) return;
        PendingStop = null;
        var result = StopProcess(record);
        var loc = LocalizationService.Instance;
        StatusMessage = loc.CurrentLanguage == LocalizationService.DefaultLanguage ? result.MessagePl : result.MessageEn;
        OnPropertyChanged(nameof(CanStopGame));
    }

    // A property rather than a constructor parameter keeps existing callers unchanged and
    // lets a test point the tracker at a fixture process store.
    public LaunchService Launch
    {
        get => launch;
        init => launch = value;
    }

    private ProcessRecord? FindTrackedGame() => launch.Tracked(Game.SteamAppId);

    private ProcessStopResult StopProcess(ProcessRecord record) => launch.Stop(record);

    // Launch options proposed for this game on the current OS; null when the
    // definition declares no requirements (e.g. Windows needs none for Among Us).
    public string? BuildLaunchProposal(string? os = null) =>
        GameLaunchOptions.SteamLaunchOptions(Game.Definition, os ?? (OperatingSystem.IsWindows() ? "windows" : "linux"));

    // Shows a plan for a SINGLE Steam account; nothing is written until accepted.
    // The proposed options come from the declarative game definition (launchRequirements
    // with provenance), never from a hard-coded string in the UI.
    [RelayCommand]
    private void PrepareLaunchOptions()
    {
        var loc = LocalizationService.Instance;
        try
        {
            var root = SteamLaunchOptionsService.FindSteamRoot();
            if (root is null)
            {
                StatusMessage = loc["Game.NoSteam"];
                return;
            }
            var proposed = BuildLaunchProposal();
            if (proposed is null)
            {
                StatusMessage = loc["Game.LaunchOptionsNotNeeded"];
                return;
            }
            var service = new SteamLaunchOptionsService(root);
            PendingPlan = service.BuildPlan(Game.SteamAppId, proposed);
            OnPropertyChanged(nameof(PlanSummary));
            StatusMessage = PendingPlan is null ? loc["Game.NoSteam"] : loc["Game.PlanReady"];
        }
        catch (Exception ex)
        {
            System.Diagnostics.Trace.WriteLine($"phaket: launch options prepare failed: {ex}");
            StatusMessage = loc["Game.LaunchOptionsError"];
        }
    }

    [RelayCommand]
    private void ConfirmLaunchOptions()
    {
        if (PendingPlan is null) return;
        var loc = LocalizationService.Instance;
        try
        {
            var root = SteamLaunchOptionsService.FindSteamRoot();
            if (root is null) return;
            var service = new SteamLaunchOptionsService(root);
            lastBackup = service.ApplyPlan(PendingPlan);
            CanRollback = true;
            PendingPlan = null;
            OnPropertyChanged(nameof(PlanSummary));
            StatusMessage = loc["Game.OptionsApplied"];
        }
        catch (Exception ex)
        {
            System.Diagnostics.Trace.WriteLine($"phaket: launch options apply failed: {ex}");
            StatusMessage = loc["Game.LaunchOptionsError"];
        }
    }

    [RelayCommand]
    private void RollbackLaunchOptions()
    {
        if (lastBackup is null) return;
        var loc = LocalizationService.Instance;
        try
        {
            var root = SteamLaunchOptionsService.FindSteamRoot();
            if (root is null) return;
            new SteamLaunchOptionsService(root).Rollback(lastBackup);
            CanRollback = false;
            lastBackup = null;
            StatusMessage = loc["Game.OptionsRolledBack"];
        }
        catch (Exception ex)
        {
            System.Diagnostics.Trace.WriteLine($"phaket: launch options rollback failed: {ex}");
            StatusMessage = loc["Game.LaunchOptionsError"];
        }
    }
}
