using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Diagnostics;
using System.Net.Http;
using System.Net.Sockets;
using System.Runtime.CompilerServices;
using System.Text.Json;
using Avalonia.Threading;
using Phaket.Core.Execution;
using Phaket.Core.Omrl;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Phaket.Models;
using Phaket.Services;

namespace Phaket.ViewModels;

public partial class ModpackCatalogViewModel : ViewModelBase, IDisposable
{
    private readonly string appDataRoot;
    private readonly ModpackStore store;
    private readonly IModpackApiClient api;
    private readonly IModpackInstallService installer;
    private readonly IModpackPublisher? publisher;
    private readonly Action openProfilesAction;
    private readonly PropertyChangedEventHandler localizationChanged;
    private CancellationTokenSource? searchCancellation;
    // PAK-146 review: the run the plan gates started (fetch or install), so closing the gate can
    // stop it and its own token reaches the fetcher and the executor.
    private CancellationTokenSource? installCancellation;
    // PAK-147 review: the pack and the game that run belongs to, captured at its start, so a late
    // answer is applied only to the choice it was started for (never to a newer SelectedPack/Game).
    private ModpackDefinition? installPack;
    private GameCatalogItem? installGame;
    // The plan the run was started with: the stop (and a failure of a run the page no longer
    // waits for) names it, so a plan of another choice is never left on the page as stopped.
    private ModpackInstallPlan? installPlan;
    // PAK-149 review: a run whose token was cancelled (the user's stop, or another pack/game) is
    // never read again, whatever its service answers: the cancelled run blocks a new one until it
    // really finished (the busy flag stays), and its late answer writes no store record and changes
    // no page state. Only the run's own end (FinishRun) releases the page.
    private bool runStopped;
    // The exception a run's call threw, if it did: a stop it answers with says nothing new.
    private Exception? installException;
    private bool disposed;
    // The prepare reading the plan: its own token, so closing the gate, disposing the page or
    // switching the pack cancels that very read instead of leaving it running unheard.
    private CancellationTokenSource? prepareCancellation;
    // Which gate the run holds: its stop names the base fetch or the install, never the other one.
    private bool IsBaseFetchRunning;
    // A prepare's own generation: an answer to a prepare the user closed is stale, even when a
    // later one is already running (the "still preparing" flag alone cannot tell them apart).
    // It is bumped by every prepare that starts, so even an answer after nothing was stopped
    // (the previous read answered, the pack is started again) belongs to the older run.
    private int prepareGeneration;
    private int selectionGeneration;
    private ModpackInstallPlan? pendingPlan;
    // The pack instance just refused because this build cannot prepare packages (see
    // CanInstallButton): the install button is not offered for it again until another pack is
    // selected, and the refusal never follows the same pack into another game.
    private ModpackDefinition? lastPublishedPack;
    private bool hasLoadedPublic;
    private GameCatalogItem? game;
    private bool loadingMore;

    public ModpackCatalogViewModel(GameCatalogItem? game, Action? openProfiles = null)
        : this(game, Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "phaket"),
            openProfiles, true) { }

    internal string AppDataRoot => appDataRoot;

    // PAK-149: a test needs the plan the page itself read and shows, so a confirmation started in
    // one page can be told apart from another page's plan of the same pack. Read-only: the page's
    // own gates and commands stay the only way anything is started.
    internal ModpackInstallPlan? PendingPlanForTest => pendingPlan;

    // The record this pack is saved under: the pack's own Id, which the store keeps for every record
    // (ModpackStore.ForGame clones it, Save keys on it). A local pack read back from the store keeps
    // it, so a repeated install rewrites its own record instead of adding one under a new id, and no
    // id is minted for the pack here. An id the store validated when it wrote (or read) the record
    // cannot be bad; one that is cannot be saved, and the caller says so in its own words.
    private static string PersistedPackId(ModpackDefinition pack) =>
        string.IsNullOrWhiteSpace(pack.Id) || pack.Id.Length > 100 || pack.Id.Any(char.IsControl)
            ? throw new InvalidDataException("The modpack id is invalid.")
            : pack.Id;

    private ModpackCatalogViewModel(GameCatalogItem? game, string appDataRoot, Action? openProfiles, bool autoLoad)
        : this(game, appDataRoot, new ModpackApiClient(CatalogSettings.Load(CatalogSettings.SettingsFile(appDataRoot)), appDataRoot),
            new ModpackInstallService(appDataRoot), openProfiles, autoLoad) { }

    internal ModpackCatalogViewModel(GameCatalogItem? game, string appDataRoot,
        IModpackApiClient? api = null, IModpackInstallService? installer = null,
        Action? openProfiles = null, bool autoLoad = true, IModpackPublisher? publisher = null)
    {
        this.appDataRoot = appDataRoot;
        this.game = game;
        this.openProfilesAction = openProfiles ?? (() => { });
        store = new ModpackStore(appDataRoot);
        this.api = api ?? new ModpackApiClient(CatalogSettings.Load(CatalogSettings.SettingsFile(appDataRoot)), appDataRoot);
        this.installer = installer ?? new ModpackInstallService(appDataRoot);
        this.publisher = publisher ?? ModpackPublishGateway.For(this.api);
        // The shell keeps one catalog view model per window, so the shared localization service
        // must not hold on to it after the window is closed: Dispose removes this handler.
        LocalizationService.Instance.PropertyChanged += localizationChanged = (_, _) =>
        {
            OnPropertyChanged(nameof(GameName));
            OnPropertyChanged(nameof(Subtitle));
            OnPropertyChanged(nameof(ContentsLabel));
            OnPropertyChanged(nameof(MyPackCount));
            OnPropertyChanged(nameof(InstallActionLabel));
            OnPropertyChanged(nameof(ReadyTitle));
            OnPropertyChanged(nameof(ReadyDescription));
            OnPropertyChanged(nameof(ProgressDescription));
            OnPropertyChanged(nameof(PlanSteps));
            OnPropertyChanged(nameof(PublishLabel));
            RefreshInstallWarnings();
            RefreshPlanState();
        };
        ReloadLocal();
        if (autoLoad) _ = RefreshPublicAsync();
    }

    public void Dispose()
    {
        // A page that is closing answers to nobody: a service answering after this changes nothing
        // on it, while both of its runs are still stopped by their own tokens.
        disposed = true;
        LocalizationService.Instance.PropertyChanged -= localizationChanged;
        searchCancellation?.Cancel();
        searchCancellation?.Dispose();
        searchCancellation = null;
        // A page closing: the read stops (its answer is dropped) and its progress never stays up.
        if (IsPlanPreparing) IsProgressOpen = false;
        // PAK-147 review: a page that goes away stops both of its runs while their calls are still
        // open. Two questions, one answer for each: the plan being read and the install/fetch
        // running; the prepare ends here, the run's own end only consumes a cancelled request.
        prepareCancellation?.Cancel();
        prepareGeneration++;
        IsPlanPreparing = false;
        prepareCancellation = null;
        // A page that is closing does not save a pack record for a run it still held (see FinishRun),
        // so the facts that record changes end here: readiness is re-read from the store, which is
        // what a run that finished its own install wrote.
        installCancellation?.Cancel();
        runStopped = true;
        IsInstallRunning = false;
        IsBaseFetchRunning = false;
        OnPropertyChanged(nameof(IsProfileReady));
        OnPropertyChanged(nameof(CanInstall));
        OnPropertyChanged(nameof(CanInstallButton));
        OnPropertyChanged(nameof(IsInstallRefused));
        OnPropertyChanged(nameof(CanPlay));
        OnPropertyChanged(nameof(ShowPlayUnavailable));
        OnPropertyChanged(nameof(InstallActionLabel));
        installException = null;
        FinishReplacedRuns(discardedRuns);
    }

    public ObservableCollection<ModpackDefinition> LocalPacks { get; } = [];
    public ObservableCollection<ModpackDefinition> PublicPacks { get; } = [];
    public ObservableCollection<ModpackDefinition> VisiblePacks { get; } = [];

    [ObservableProperty] private bool showPublic;
    [ObservableProperty] private string searchText = "";
    [ObservableProperty] private bool isLoading;
    [ObservableProperty] private bool isOffline;
    public bool IsRefreshing => IsLoading && ShowPublic;
    partial void OnIsLoadingChanged(bool value)
    {
        OnPropertyChanged(nameof(IsRefreshing));
        OnPropertyChanged(nameof(IsLocalEmpty));
        OnPropertyChanged(nameof(IsPublicEmpty));
    }
    [ObservableProperty] private bool isEmpty;
    [ObservableProperty] private bool hasMore;
    [ObservableProperty] private string? nextCursor;
    [ObservableProperty] private ModpackDefinition? selectedPack;
    [ObservableProperty] private string? statusKey;
    public bool HasStatus => !string.IsNullOrWhiteSpace(StatusKey);
    [ObservableProperty] private bool isPlanOpen;
    [ObservableProperty, NotifyPropertyChangedFor(nameof(DownloadDone), nameof(DownloadActive), nameof(ApplyActive), nameof(ApplyDone))] private bool isPlanPreparing;
    [ObservableProperty, NotifyPropertyChangedFor(nameof(RunPackName), nameof(RunPackLine))] private bool isProgressOpen;
    [ObservableProperty] private bool isFailureOpen;
    [ObservableProperty] private bool isInstallRunning;
    // The busy fact is part of what the install button offers: a stopped run keeps it.
    partial void OnIsInstallRunningChanged(bool value) => OnPropertyChanged(nameof(CanInstallButton));
    // The panel's two buttons read the same facts: an opened panel, a final answer and the reason
    // it names change the label and what "Retry" is allowed to be.
    private void NotifyFailureAction()
    {
        RetryInstallCommand.NotifyCanExecuteChanged();
        OnPropertyChanged(nameof(RetryLabel));
    }
    partial void OnIsFailureOpenChanged(bool value) => NotifyFailureAction();
    [ObservableProperty] private double installProgress;
    // F3: a public package carries no path from this device, so the archive of a Nexus item is picked here first.
    [ObservableProperty] private bool isNexusPickerOpen;
    [ObservableProperty] private NexusManualViewModel? nexusPicker;
    private ModpackMod? pendingNexusItem;
    partial void OnInstallProgressChanged(double value)
    {
        OnPropertyChanged(nameof(ProgressDescription));
        OnPropertyChanged(nameof(ProgressPercent));
        OnPropertyChanged(nameof(DownloadDone));
        OnPropertyChanged(nameof(DownloadActive));
        OnPropertyChanged(nameof(ApplyActive));
        OnPropertyChanged(nameof(ApplyDone));
    }

    // PAK-150 (mockup 04): the run as steps a player reads. The service reports one number:
    // below 55 % it downloads, then it verifies and applies (see ProgressDescription).
    public string ProgressPercent => $"{Math.Round(InstallProgress)} %";
    public bool DownloadDone => !IsPlanPreparing && InstallProgress >= 55;
    public bool DownloadActive => !IsPlanPreparing && InstallProgress < 55;
    public bool ApplyActive => !IsPlanPreparing && InstallProgress >= 55 && InstallProgress < 100;
    public bool ApplyDone => !IsPlanPreparing && InstallProgress >= 100;
    public string RunPackName => installPack?.Name ?? SelectedPack?.Name ?? "";
    public string RunPackLine => string.Format(LocalizationService.Instance["Install.TakesAMoment"], RunPackName);
    public string DoneBody => string.Format(LocalizationService.Instance["Install.DoneBody"], DonePackName);
    partial void OnDonePackNameChanged(string value) => OnPropertyChanged(nameof(DoneBody));
    // The failure's own key, for the curious and for a bug report; the window speaks plain words.
    public string FailureCode => string.Format(LocalizationService.Instance["Install.Code"], InstallErrorDetail ?? InstallErrorKey ?? "Catalog.InstallFailed");

    // PAK-150 (mockup 05): a run of the page's own choice that finished and was saved says so
    // in its own window. A stopped or replaced run never reaches it (see SaveInstalledPack).
    [ObservableProperty] private bool isDoneOpen;
    [ObservableProperty] private string donePackName = "";

    [RelayCommand]
    private void CloseDone() => IsDoneOpen = false;

    [RelayCommand]
    private async Task PlayFromDoneAsync()
    {
        IsDoneOpen = false;
        if (CanPlay) await StartInstallCommand.ExecuteAsync(null);
    }
    [ObservableProperty] private string? installErrorKey;
    // The failure's own reason when the shared key would promise something the run did not do
    // (a refusal that came after reading, not before). Null means the key describes it exactly.
    [ObservableProperty] private string? installErrorDetail;
    // True when the reason is "this feature is off in this build": the panel then offers only
    // "Close", because asking again cannot repair anything. Derived from the failure itself, not
    // from a key, so two different reasons can never share one label.
    private bool isFailureFinal;
    public bool IsFailureFinal
    {
        get => isFailureFinal;
        set
        {
            if (isFailureFinal == value) return;
            isFailureFinal = value;
            OnPropertyChanged(nameof(IsFailureFinal));
            OnPropertyChanged(nameof(RetryLabel));
        }
    }
    [ObservableProperty] private ModPackViewModel? editor;
    public ObservableCollection<string> InstallPlanWarnings { get; } = [];

    public GameCatalogItem? Game
    {
        get => game;
        set
        {
            if (ReferenceEquals(game, value)) return;
            game = value;
            OnPropertyChanged();
            // A plan being read belongs to the previous game (and to the pack it was asked for):
            // switching the game drops it before the selection below replaces that pack too.
            CancelPrepare();
            // PAK-149 review: a run of the previous game is that game's question. Its token is
            // stopped here (a late answer is then dropped, never shown over this game); the busy
            // flag stays until the run really ends, so a new one cannot start beside it.
            StopRun(replacedByChoice: true);
            OnPropertyChanged(nameof(GameName));
            OnPropertyChanged(nameof(Subtitle));
            OnPropertyChanged(nameof(HasGame));
            hasLoadedPublic = false;
            PublicPacks.Clear();
            IsOffline = false;
            // A refusal named the previous game's pack: this game's packs are a new question.
            materializationRefusedPack = null;
            materializationRefusedGame = null;
            materializationRefusedKey = null;
            materializationRefusedDetail = null;
            // The same view model is reused for every game, so nothing from the previous one
            // may stay selected: publication and installation always follow the current game.
            SelectedPack = null;
            StatusKey = null;
            ReloadLocal();
            _ = RefreshPublicAsync();
        }
    }

    public string GameName => Game?.Title ?? LocalizationService.Instance["Shell.NoGame"];
    public string Subtitle => string.Format(LocalizationService.Instance["Catalog.Subtitle"], GameName);
    public string SelectedMeta => SelectedPack is null ? "" : string.Format(LocalizationService.Instance["Catalog.AuthorVersionFormat"], SelectedPack.Author, SelectedPack.Version);
    public string ContentsLabel => SelectedPack is null ? "" : string.Format(LocalizationService.Instance["Catalog.Contents"], ModsLabel(SelectedPack.Items.Count));
    // Same counted noun as PluralCountConverter in XAML, without a converter call.
    private static string ModsLabel(int count) => PluralCountConverter.Label(count);
    public bool HasGame => Game is not null;
    public bool ShowCatalog => Editor is null;
    public bool HasEditor => Editor is not null;
    public bool IsLocalTab => !ShowPublic;
    public bool IsPublicTab => ShowPublic;
    public int MyPackCount => LocalPacks.Count(p => !IsCleanGamePack(p));
    public bool HasSelectedPack => SelectedPack is not null;
    public bool HasNoSelection => SelectedPack is null;
    public bool CanShowEditor => !ShowPublic && SelectedPack is not null;
    public bool IsLocalEmpty => !ShowPublic && VisiblePacks.Count == 0 && !IsLoading;
    public bool IsPublicEmpty => ShowPublic && VisiblePacks.Count == 0 && !IsLoading;
    public bool HasQuery => !string.IsNullOrWhiteSpace(SearchText);
    public bool CanLoadMore => ShowPublic && HasMore && !IsLoading;
    public bool IsProfileReady => SelectedPack is not null && HasInstalledProfile(SelectedPack);
    public bool CanInstall => SelectedPack is not null && !IsProfileReady;
    public bool CanPlay => IsProfileReady && Game?.SelectedInstallation?.Store == "steam";
    public bool ShowPlayUnavailable => IsProfileReady && !CanPlay;
    // The install button is not offered for the pack just refused as impossible to prepare in
    // this build: the page already told the user that this action cannot run. The refusal is
    // parked with its pack and game, so switching to another game and back does not carry it.
    private ModpackDefinition? materializationRefusedPack;
    private GameCatalogItem? materializationRefusedGame;
    // Which disabled feature stopped that pack: the card then names that one, not a generic one.
    private string? materializationRefusedKey;
    private string? materializationRefusedDetail;
    private bool IsSelectedPackRefused => materializationRefusedPack is not null
        && ReferenceEquals(SelectedPack, materializationRefusedPack) && ReferenceEquals(game, materializationRefusedGame);
    public bool CanInstallButton => CanInstall && !IsSelectedPackRefused && !IsInstallRunning;
    // The page must not promise an install it does not offer: when a gate is closed for the
    // selected pack, the readiness card says so instead of "you can install this modpack".
    public bool IsInstallRefused => CanInstall && IsSelectedPackRefused;
    public string ReadyTitle => LocalizationService.Instance[IsProfileReady ? "Catalog.ReadyInstalledTitle"
        : IsInstallRefused ? "Catalog.ReadyRefusedTitle" : "Catalog.ReadyTitle"];
    // The refused card says why in the words that stopped that pack, not in a generic sentence: the
    // two disabled features never share one, and a refusal that came after reading keeps its own.
    public string ReadyDescription => IsInstallRefused
        ? LocalizationService.Instance["Catalog.ReadyRefusedDescription"].Replace("{reason}",
            ShortReason(materializationRefusedDetail ?? materializationRefusedKey ?? "Catalog.InstallPackageUnavailable"),
            StringComparison.Ordinal)
        : LocalizationService.Instance[IsProfileReady ? "Catalog.ReadyInstalledDescription" : "Catalog.ReadyDescription"];
    // The card names the fact in one sentence: the failure's message starts with it, so the card
    // takes that sentence and leaves the rest of the panel's text where it belongs.
    private static string ShortReason(string key)
    {
        var text = LocalizationService.Instance[key];
        var end = text.IndexOf(". ", StringComparison.Ordinal);
        return end < 0 ? text : text[..(end + 1)];
    }
    public string InstallActionLabel => LocalizationService.Instance[IsProfileReady ? "Catalog.Play" : "Catalog.Install"];
    // Publication is offered for the user's own packs only, and never twice at the same time.
    public bool HasPublishAction => publisher is not null && !ShowPublic && SelectedPack is not null;
    public bool CanPublish => HasPublishAction && !IsPublishing;
    public string PublishLabel => LocalizationService.Instance[IsPublishing ? "Catalog.Publishing" : "Catalog.Publish"];
    [ObservableProperty] private bool isPublishing;
    [ObservableProperty] private string? publishMessage;
    public bool HasPublishMessage => !string.IsNullOrWhiteSpace(PublishMessage);
    partial void OnPublishMessageChanged(string? value) => OnPropertyChanged(nameof(HasPublishMessage));
    partial void OnIsPublishingChanged(bool value)
    {
        OnPropertyChanged(nameof(CanPublish));
        OnPropertyChanged(nameof(PublishLabel));
    }
    public string ProgressDescription => LocalizationService.Instance[InstallProgress < 55 ? "Catalog.InstallDownloading"
        : InstallProgress < 100 ? "Catalog.InstallVerifying" : "Catalog.InstallComplete"];
    // While a plan is only being read, its progress is the reading: nothing is downloading yet, and
    // the running install's own words are the ones that say "downloading". Public because the
    // compiled binding reads it through the page's type.
    public string ProgressLine => LocalizationService.Instance[IsPlanPreparing
        ? "Catalog.InstallWorking" : "Catalog.InstallProgressDescription"];

    // PAK-146: a preview only ever asks to fetch the base. A real plan reaches this point with
    // the base already verified, so the notice is empty there. The row needs something to say
    // even for a preview the host filled in (no steps), so it always carries the consent text.
    public bool HasBaseFetchNotice => pendingPlan is { BaseFetchRequired: true };
    // What the button will do: fetch that one build, or run the plan.
    public string PlanConfirmLabel => LocalizationService.Instance[
        pendingPlan is not { BaseFetchRequired: true } ? "Catalog.ConfirmInstall" : "Catalog.ConfirmFetch"];
    // The confirmation is one question at a time: the fetch gate, or the full plan.
    public bool CanConfirmPlan => pendingPlan is { } plan
        && (plan.BaseFetchRequired ? plan.CanFetch : plan.CanInstall);

    // PAK-146: what accepting the preview will do about the base game, in plain words. Empty when
    // the base is already in the cache.
    public string BaseFetchNotice => HasBaseFetchNotice
        ? string.Join(Environment.NewLine, new[]
            {
                LocalizationService.Instance["Catalog.InstallBaseFetchRequired"],
                string.Join(" · ", new[] { pendingPlan!.BaseStore, pendingPlan.BaseVersion, pendingPlan.BaseDepotId, pendingPlan.BaseManifestId }
                    .Where(value => !string.IsNullOrEmpty(value))),
                LocalizationService.Instance["Catalog.InstallBaseFetchPinned"],
            }.Where(line => line.Length > 0))
        : "";

    // PAK-146: the failure panel's button. Asking again only helps for a run whose cause may be
    // gone (an install that failed on the files or the connection); the features disabled in this
    // build are named by the failure itself, so offering "retry" there would promise a repair it
    // cannot make.
    public string RetryLabel => LocalizationService.Instance[IsFailureFinal ? "Catalog.Close" : "Catalog.Retry"];
    // What the failure panel says: its key, or the plan's own reason when that one is the fact.
    public string InstallErrorText => LocalizationService.Instance[InstallErrorDetail ?? InstallErrorKey ?? "Catalog.InstallFailed"];

    // A step is a key, or a key with its own detail ("<key> · <detail>"): the key is always the
    // localised part, the detail is the same in every language (store, version, mod name).
    public IReadOnlyList<string> PlanSteps => pendingPlan?.Steps.Select(step =>
    {
        if (!step.StartsWith("Catalog.", StringComparison.Ordinal)) return step;
        var separator = step.IndexOf(" · ", StringComparison.Ordinal);
        return separator < 0
            ? LocalizationService.Instance[step]
            : LocalizationService.Instance[step[..separator]] + step[separator..];
    }).ToArray() ??
    [
        LocalizationService.Instance["Catalog.PlanCheck"],
        LocalizationService.Instance["Catalog.PlanDownload"],
        LocalizationService.Instance["Catalog.PlanRestore"]
    ];

    private void RefreshInstallWarnings()
    {
        InstallPlanWarnings.Clear();
        if (pendingPlan is null) return;
        foreach (var code in pendingPlan.Warnings)
            InstallPlanWarnings.Add(code == "GITHUB_HASH_UNVERIFIED"
                ? LocalizationService.Instance[code]
                : code.StartsWith("MOD_COMPATIBILITY_UNTESTED|", StringComparison.Ordinal)
                    ? UntestedWarning(code)
                    : LocalizationService.Instance["ModInstall.WarningOther"] + " " + code);
    }

    // PAK-97: an NT pair travels as "MOD_COMPATIBILITY_UNTESTED|<full>|<dll>".
    private static string UntestedWarning(string code)
    {
        var parts = code.Split('|');
        return parts.Length == 3
            ? Phaket.Core.Omrl.ErrorMessages.Format("MOD_COMPATIBILITY_UNTESTED", LocalizationService.Instance.CurrentLanguage,
                new Dictionary<string, string> { ["full"] = parts[1], ["dll"] = parts[2] })
            : code;
    }

    partial void OnStatusKeyChanged(string? value) => OnPropertyChanged(nameof(HasStatus));

    partial void OnShowPublicChanged(bool value)
    {
        OnPropertyChanged(nameof(IsRefreshing));
        OnPropertyChanged(nameof(IsLocalTab));
        OnPropertyChanged(nameof(IsPublicTab));
        OnPropertyChanged(nameof(CanShowEditor));
        OnPropertyChanged(nameof(HasPublishAction));
        OnPropertyChanged(nameof(CanPublish));
        SelectedPack = null;
        StatusKey = null;
        PublishMessage = null;
        Filter();
        if (value && !hasLoadedPublic) _ = RefreshPublicAsync();
    }

    partial void OnSearchTextChanged(string value)
    {
        OnPropertyChanged(nameof(HasQuery));
        Filter();
        if (ShowPublic) QueuePublicSearch();
    }

    partial void OnSelectedPackChanged(ModpackDefinition? value)
    {
        IsDoneOpen = false;
        if (!ReferenceEquals(value, lastPublishedPack)) PublishMessage = null;
        OnPropertyChanged(nameof(ReadyTitle));
        OnPropertyChanged(nameof(ReadyDescription));
        OnPropertyChanged(nameof(SelectedMeta));
        OnPropertyChanged(nameof(ContentsLabel));
        OnPropertyChanged(nameof(HasSelectedPack));
        OnPropertyChanged(nameof(HasNoSelection));
        OnPropertyChanged(nameof(CanShowEditor));
        OnPropertyChanged(nameof(IsProfileReady));
        OnPropertyChanged(nameof(CanInstall));
        OnPropertyChanged(nameof(CanPlay));
        OnPropertyChanged(nameof(ShowPlayUnavailable));
        OnPropertyChanged(nameof(CanInstallButton));
        OnPropertyChanged(nameof(IsInstallRefused));
        OnPropertyChanged(nameof(InstallActionLabel));
        OnPropertyChanged(nameof(HasPublishAction));
        OnPropertyChanged(nameof(CanPublish));
        var generation = ++selectionGeneration;
        // A plan is that pack's answer, never another's: choosing a pack while one is being read
        // stops the read, so the answer that arrives later cannot open its gate for another pack.
        // A plan already on screen is that pack's too: the confirmation and the retry must not
        // start it for this one, so the choice drops it with the read (the next entry plans this
        // pack itself). A refusal is not a plan on screen: it was decided before this choice and
        // is cleared by CloseFailure, not by clicking around (the service no longer answers once
        // it is parked).
        CancelPrepare();
        // PAK-149 review: a run of the previous pack is stopped with it. Its token is cancelled,
        // its late answer is dropped (it was started for the previous choice) and the busy flag
        // stays until the run really ends: this choice is not offered a run beside one that may
        // still be writing.
        StopRun(replacedByChoice: true);
        if (pendingPlan is not null)
        {
            pendingPlan = null;
            IsPlanOpen = false;
            InstallPlanWarnings.Clear();
            OnPropertyChanged(nameof(PlanSteps));
            RefreshPlanState();
        }
        if (value is not null && ShowPublic && value.Slug is { } slug) _ = LoadDetailsAsync(slug, generation);
    }

    internal void ReloadLocal()
    {
        LocalPacks.Clear();
        if (Game is not null)
            foreach (var pack in store.ForGame(Game.Definition.Slug).Where(p => !IsCleanGamePack(p))) LocalPacks.Add(pack);
        OnPropertyChanged(nameof(MyPackCount));
        Filter();
    }

    private void Filter()
    {
        var source = ShowPublic ? PublicPacks : LocalPacks;
        var query = SearchText.Trim();
        VisiblePacks.Clear();
        foreach (var pack in source.Where(p => query.Length == 0 || Matches(p, query))) VisiblePacks.Add(pack);
        IsEmpty = VisiblePacks.Count == 0 && !IsLoading;
        OnPropertyChanged(nameof(IsLocalEmpty));
        OnPropertyChanged(nameof(IsPublicEmpty));
        OnPropertyChanged(nameof(CanLoadMore));
    }

    private static bool Matches(ModpackDefinition pack, string query) =>
        pack.Name.Contains(query, StringComparison.OrdinalIgnoreCase)
        || pack.Author.Contains(query, StringComparison.OrdinalIgnoreCase)
        || pack.Items.Any(item => item.Name.Contains(query, StringComparison.OrdinalIgnoreCase));

    private static bool IsCleanGamePack(ModpackDefinition pack) =>
        string.Equals(pack.Name.Trim(), "Czysta gra", StringComparison.OrdinalIgnoreCase)
        || string.Equals(pack.Name.Trim(), "Clean game", StringComparison.OrdinalIgnoreCase);

    private bool HasInstalledProfile(ModpackDefinition pack) => FindInstalledProfile(pack) is not null;

    private GameProfile? FindInstalledProfile(ModpackDefinition pack)
    {
        if (Game is null || !string.Equals(pack.GameId, Game.Definition.Slug, StringComparison.OrdinalIgnoreCase)) return null;
        var enabledItems = pack.Items.Where(item => item.Enabled).ToArray();
        // No profile file means nothing is installed; opening the store would seed and save one.
        if (enabledItems.Length == 0 || !File.Exists(Path.Combine(appDataRoot, "profiles.json"))) return null;
        return new ProfileStore(appDataRoot).For(pack.GameId).Profiles.FirstOrDefault(profile =>
            string.Equals(profile.Name, pack.Name, StringComparison.OrdinalIgnoreCase)
            && enabledItems.All(item => profile.Mods.Any(mod => string.Equals(mod.Name, item.Name, StringComparison.OrdinalIgnoreCase)
                && string.Equals(mod.Version, item.Version, StringComparison.OrdinalIgnoreCase))));
    }

    private void QueuePublicSearch()
    {
        searchCancellation?.Cancel();
        searchCancellation?.Dispose();
        searchCancellation = new CancellationTokenSource();
        _ = SearchAfterTypingAsync(searchCancellation.Token);
    }

    private async Task SearchAfterTypingAsync(CancellationToken cancellationToken)
    {
        try
        {
            await Task.Delay(250, cancellationToken);
            await RefreshPublicAsync(cancellationToken);
        }
        catch (OperationCanceledException) { }
    }

    [RelayCommand]
    private async Task RefreshPublicAsync(CancellationToken cancellationToken = default)
    {
        if (Game is null) return;
        IsLoading = true;
        StatusKey = null;
        var gameId = Game.Definition.Slug;
        var query = SearchText;
        try
        {
            var result = await api.SearchAsync(gameId, query, cancellationToken: cancellationToken);
            await Dispatcher.UIThread.InvokeAsync(() =>
            {
                if (Game?.Definition.Slug != gameId || SearchText != query) return;
                hasLoadedPublic = true;
                PublicPacks.Clear();
                foreach (var pack in result.Packages) PublicPacks.Add(pack);
                NextCursor = result.NextCursor;
                HasMore = result.NextCursor is not null;
                IsOffline = result.IsOffline;
                StatusKey = result.IsOffline ? "Catalog.Offline" : null;
                // Only a public selection can disappear from the public list; a local pack (no slug)
                // the user picked stays selected, and so does the read it started.
                if (SelectedPack is { IsPublic: true } selected && !PublicPacks.Any(p => p.Slug == selected.Slug)) SelectedPack = null;
                Filter();
            });
        }
        catch (OperationCanceledException) { }
        catch (Exception ex) when (ex is HttpRequestException or SocketException or TaskCanceledException or IOException or UriFormatException)
        {
            await Dispatcher.UIThread.InvokeAsync(() =>
            {
                if (Game?.Definition.Slug == gameId && SearchText == query)
                {
                    IsOffline = true;
                    StatusKey = "Catalog.Offline";
                    Filter();
                }
            });
        }
        finally
        {
            await Dispatcher.UIThread.InvokeAsync(() =>
            {
                IsLoading = false;
                Filter();
            });
        }
    }

    [RelayCommand]
    private async Task LoadMoreAsync()
    {
        if (Game is null || !HasMore || loadingMore) return;
        loadingMore = true;
        try
        {
            var result = await api.SearchAsync(Game.Definition.Slug, SearchText, NextCursor);
            foreach (var pack in result.Packages) PublicPacks.Add(pack);
            NextCursor = result.NextCursor;
            HasMore = result.NextCursor is not null;
            IsOffline = result.IsOffline;
            Filter();
        }
        finally { loadingMore = false; }
    }

    private async Task LoadDetailsAsync(string slug, int generation)
    {
        try
        {
            var detail = await api.GetAsync(slug);
            await Dispatcher.UIThread.InvokeAsync(() =>
            {
                if (generation != selectionGeneration || detail is null) return;
                var current = PublicPacks.FirstOrDefault(p => p.Slug == slug);
                if (current is null) return;
                current.Items = detail.Items;
                current.Description = detail.Description;
                SelectedPack = current;
            });
        }
        catch (Exception ex) when (ex is HttpRequestException or SocketException or TaskCanceledException or IOException or JsonException)
        {
            await Dispatcher.UIThread.InvokeAsync(() => { if (generation == selectionGeneration) StatusKey = "Catalog.Offline"; });
        }
    }

    [RelayCommand]
    private void SelectPack(ModpackDefinition? pack)
    {
        SelectedPack = pack;
        StatusKey = null;
    }

    [RelayCommand] private void OpenProfiles() => openProfilesAction();
    [RelayCommand] private void ShowLocal() => ShowPublic = false;
    [RelayCommand] private void ShowPublicPacks() => ShowPublic = true;

    [RelayCommand]
    private void OpenEditor()
    {
        if (SelectedPack is null || ShowPublic) return;
        OpenEditor(SelectedPack, isNew: false);
    }

    [RelayCommand]
    private void CreatePack()
    {
        if (Game is null || ShowPublic) return;
        OpenEditor(new ModpackDefinition
        {
            Name = LocalizationService.Instance["Catalog.NewPack"],
            Author = LocalizationService.Instance["Catalog.LocalAuthor"],
            Version = "1.0.0",
            GameId = Game.Definition.Slug,
        }, isNew: true);
    }

    private void OpenEditor(ModpackDefinition pack, bool isNew)
    {
        Editor = new ModPackViewModel(pack, store, () =>
        {
            Editor = null;
            OnPropertyChanged(nameof(HasEditor));
            OnPropertyChanged(nameof(ShowCatalog));
            ReloadLocal();
        }, AppDataRoot, isNew);
        OnPropertyChanged(nameof(Editor));
        OnPropertyChanged(nameof(HasEditor));
        OnPropertyChanged(nameof(ShowCatalog));
    }

    [RelayCommand]
    private async Task PublishAsync()
    {
        var pack = SelectedPack;
        // A run this page still holds (even one it stopped) writes the same pack tree: publishing
        // it now would hand out a package of a half-written tree.
        if (publisher is null || pack is null || ShowPublic || IsPublishing || IsInstallRunning || IsPlanPreparing
            || installCancellation is not null) return;
        if (pack.Items.Count == 0)
        {
            PublishMessage = LocalizationService.Instance["Catalog.PublishInvalid"];
            return;
        }

        IsPublishing = true;
        PublishMessage = null;
        string slug = ModpackPublishGateway.SlugOf(pack);
        bool createNew = pack.PublicVersion is null;
        try
        {
            var result = await publisher.PublishAsync(pack, slug, createNew);
            pack.Slug = result.Slug;
            pack.PublicVersion = result.Version;
            lastPublishedPack = pack;
            try { store.Save(pack); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException or ArgumentException)
            { System.Diagnostics.Trace.TraceWarning("The published modpack slug could not be saved: {0}", ex); }
            PublishMessage = string.Format(LocalizationService.Instance["Catalog.PublishSuccess"], result.Slug, result.Version);
        }
        catch (Exception ex)
        {
            System.Diagnostics.Trace.TraceWarning("Modpack publication failed: {0}", ex);
            PublishMessage = LocalizationService.Instance[ex is ArgumentException or InvalidOperationException
                ? "Catalog.PublishInvalid" : "Catalog.PublishFailed"];
        }
        finally { IsPublishing = false; }
    }

    [RelayCommand]
    private async Task StartInstallAsync()
    {
        // Fire-and-forget entries hold one command of their own until that run ends, so a page that
        // closes (or stops the preparation) sees the read it started finish with it.
        await TrackedRunAsync(PrepareFlowAsync());
    }

    // Nothing is added around the run: its own answer decides every change it makes.
    private static async Task TrackedRunAsync(Task run) => await run;

    private async Task PrepareFlowAsync()
    {
        // The pack and the game this answer is about, captured once: a late plan never opens a gate
        // for another choice, and the question asked is the one every step below is about.
        var pack = SelectedPack;
        var preparedFor = Game;
        if (disposed) return;
        if (pack is null || preparedFor is null) return;
        // One installation at a time: the plan and the file writes belong to this view model and
        // navigating back to the tab must not start a second, parallel run of the same pack.
        if (IsInstallRunning || IsPlanPreparing) return;
        // A run this page still holds but no longer waits for is set aside; one that really is open
        // refuses this new run (see TryReplaceRun).
        if (!TryReplaceRun()) return;
        // PAK-148: every entry (the button, a retry, a picked Nexus archive) crosses the same gate
        // first. A preview could only be accepted to fetch a base, and fetching is off in this
        // build, so planning it would read the game and answer nothing new. The page's own word for
        // a stopped pack is kept, so a retry cannot unlock a gate the user was already told about.
        if (IsSelectedPackRefused)
        {
            // The panel shows that pack's own reason even after Close cleared the run's fields,
            // instead of staying closed over a gate this page would not run.
            InstallErrorDetail = materializationRefusedDetail;
            InstallErrorKey = materializationRefusedKey ?? "Catalog.InstallPackageUnavailable";
            InstallErrorFinal(true);
            IsPlanOpen = false;
            // The parked reason is a new question: a plan whose gate is still open is not shown over
            // it, and the page's confirmation has nothing to start.
            pendingPlan = null;
            InstallPlanWarnings.Clear();
            OnPropertyChanged(nameof(PlanSteps));
            RefreshPlanState();
            IsFailureOpen = true;
            return;
        }
        if (HasInstalledProfile(pack))
        {
            // The profile is that pack's, in the game it was read for: a page that no longer shows
            // them launches nothing.
            if (CanPlay && preparedFor.SteamAppId.Length > 0 && FindInstalledProfile(pack) is { } profile)
            {
                var profiles = new ProfileStore(appDataRoot);
                var previous = profiles.For(pack.GameId).ActiveProfileId;
                try
                {
                    profiles.SetActive(pack.GameId, profile.Id);
                    var launched = ReferenceEquals(SelectedPack, pack) && ReferenceEquals(Game, preparedFor)
                        && new LaunchService().LaunchGame(preparedFor.SteamAppId);
                    if (launched) StatusKey = "Catalog.LaunchStarted";
                    else
                    {
                        if (previous is not null) profiles.SetActive(pack.GameId, previous);
                        StatusKey = "Catalog.PlayUnavailable";
                    }
                }
                catch (Exception) { StatusKey = "Catalog.PlayUnavailable"; }
            }
            else StatusKey = "Catalog.PlayUnavailable";
            return;
        }
        // ModpackInstallService refuses to plan a public package whose Nexus item has no local archive,
        // so the user is asked for that file before any plan or write happens.
        if (pack.IsPublic && FirstNexusItemWithoutArchive(pack) is { } missing)
        {
            OpenNexusPicker(missing);
            return;
        }
        // A new read takes the page over: the previous read (one answered while another started)
        // is stopped and its answer becomes stale, while everything the new read is about to show
        // is set by this entry, not by the cancelled answer.
        CancelPrepare();
        IsPlanPreparing = true;
        IsProgressOpen = true;
        OnPropertyChanged(nameof(ProgressLine));
        var generation = ++prepareGeneration;
        // The new read owns the gate: whatever the previous one left on the page is not this run's
        // (the panel does not describe the read that is over; the previous run's late answer is
        // stale by its generation or its token, see ReportPreparedPlan/ReportPrepareStopped).
        IsFailureOpen = false;
        InstallErrorKey = null;
        InstallErrorDetail = null;
        IsFailureFinal = false;
        InstallPlanWarnings.Clear();
        // The pack and the game this answer is about: a late plan never opens a gate for another one.
        var cancellation = prepareCancellation = new CancellationTokenSource();
        try
        {
            var plan = await installer.PrepareAsync(preparedFor, pack, cancellation.Token);
            // The service may answer on a thread pool thread (the run's await left the UI thread);
            // the page lives on the UI thread.
            await OnUiThreadAsync(() => ApplyPreparedPlan(generation, cancellation, pack, preparedFor, plan));
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
        {
            // A stop the service throws while working is already on the page (CloseFailure wrote
            // its words); this run only ends, it never replaces them, and its progress closes if
            // the stop left it open.
            await OnUiThreadAsync(() =>
            {
                // Only the read still holding the page may close it: a later read keeps its own gate.
                bool current = generation == prepareGeneration && ReferenceEquals(prepareCancellation, cancellation);
                ReportPrepareStopped(generation, cancellation);
                // A read that was already answered does not take another gate with its late stop.
                if (current && IsPlanPreparing) CancelPrepare();
            });
        }
        catch (Exception ex)
        {
            // The run's own token answers here when it was stopped or timed out, not the user: that
            // is a failed read, and the page says so instead of claiming a stop nobody made.
            await OnUiThreadAsync(() => ReportPreparedPlan(generation, pack, preparedFor, ex, cancellation));
        }
    }

    // Everything a prepare holds that is still live, dropped: its token is cancelled (the service
    // sees it while its call is still open), a read that is still working becomes stale by
    // generation, and the progress that read shows closes. Any call takes the read's token, so a
    // stopped read never keeps answering a page the user already left; nothing is dropped twice.
    private void CancelPrepare()
    {
        // A read that already ended (its answer was applied, or its stop recorded) left no progress
        // to close: closing it here would take away the gate of whatever the answer opened instead.
        var wasReading = IsPlanPreparing;
        prepareCancellation?.Cancel();
        prepareCancellation = null;
        if (wasReading) prepareGeneration++;
        IsPlanPreparing = false;
        if (!IsInstallRunning) OnPropertyChanged(nameof(ProgressLine));
        if (wasReading && !IsInstallRunning) IsProgressOpen = false;
    }

    // The stop of a read the run this page holds was reading: once the run is stopped, a read that
    // was started for it opens no gate whatever it answers (see ApplyPreparedPlan).
    private void StopTheRead()
    {
        prepareCancellation?.Cancel();
        prepareCancellation = null;
        prepareGeneration++;
        IsPlanPreparing = false;
    }

    // PAK-149 review: one stop for the run, wherever the user makes it (the progress gate, the
    // plan gate, the failure panel, another pack or game). The run's token is cancelled so the
    // fetcher and the executor see it, a stop the user asked for writes its own words, and the
    // run is marked stopped: nothing it answers afterwards (a store record, a status line, a
    // failure) is ever read. The busy flag is NOT cleared here: the page stops offering another
    // run, and only the stopped run's own end (FinishRun) releases it - a service that ignores its
    // token may still be writing, and a second run of the same tree must never start beside it.
    private void StopRun(bool replacedByChoice)
    {
        installCancellation?.Cancel();
        if (installCancellation is null) return;
        runStopped = true;
        // The selection change itself is not a stop the user asked for: it only drops the answer.
        if (!replacedByChoice && !IsRunCancelled(InstallErrorKey)) ReportCancelled(installPlan, baseFetch: IsBaseFetchRunning);
    }

    // A prepare nobody waits for any more: the pack changed, the page closed or the gate was
    // closed. Its generation no longer matches, so the plan is dropped and no gate is opened.
    private void ReportPrepareStopped(int generation, CancellationTokenSource cancellation)
    {
        // Only the run still holding the page ends it: a later read (its own generation and token)
        // keeps its gate open, whatever an older, stopped read answers afterwards. A service that
        // ignores the stop may throw long after the page answered; it changes nothing then.
        if (generation != prepareGeneration || !ReferenceEquals(prepareCancellation, cancellation)) return;
        if (!IsPlanPreparing) EndPreparedRun();
    }

    // The read this page still holds is over, whatever it answered: its token is dropped, its busy
    // flag ends, and a stale answer (a solved read, another choice) leaves no progress behind. A
    // later read has its own generation and token, so its gate is never closed here.
    // A read that ends while the page is closing changes nothing here (see ApplyPreparedPlan and
    // ReportPreparedPlan), and its progress closes with it: nothing can stay "preparing" after it.
    private void EndPreparedRun()
    {
        prepareCancellation = null;
        if (!IsPlanPreparing) return;
        IsPlanPreparing = false;
        if (!IsInstallRunning) IsProgressOpen = false;
        if (!IsInstallRunning) OnPropertyChanged(nameof(ProgressLine));
    }

    // The plan the service read, decided by the page's gates. Runs on the UI thread.
    private void ApplyPreparedPlan(int generation, CancellationTokenSource cancellation,
        ModpackDefinition pack, GameCatalogItem preparedFor, ModpackInstallPlan plan)
    {
        // The panel or the view model was closed, another pack or game was chosen, or the run's own
        // token was cancelled while the service read: the service worked for a choice that is no
        // longer the question, so its answer is dropped here instead of being shown as a failure
        // to the new one (see ReportPreparedPlan for the real failures). A read whose gate is
        // already gone (its progress closed) answers to nobody either.
        if (generation != prepareGeneration || !ReferenceEquals(prepareCancellation, cancellation)
            || cancellation.IsCancellationRequested || !ReferenceEquals(SelectedPack, pack) || !ReferenceEquals(Game, preparedFor))
        {
            if (generation == prepareGeneration && ReferenceEquals(prepareCancellation, cancellation)) EndPreparedRun();
            return;
        }
        // A stop of the run this page held left the progress gate closed: the answer of that run
        // opens nothing (see the entry of a new run). The token alone is not enough, because a
        // later read cancels the earlier one without closing that gate.
        if (runStopped && !IsProgressOpen)
        {
            EndPreparedRun();
            return;
        }
        // Read before EndPreparedRun, which closes the progress itself: only a panel the user
        // closed while the read ran keeps this answer from opening.
        bool gateOpen = IsProgressOpen;
        EndPreparedRun();
        // The page is closing or the panel was already closed: nothing opens on it.
        if (disposed || !gateOpen) return;
        pendingPlan = plan;
        ShowPlan(plan);
        // The read is over: its progress closes before its answer opens a gate or a refusal.
        IsProgressOpen = false;
        // PAK-146 fail-closed: a plan without the cached base is a preview the user may
        // accept only when Phaket can actually fetch that build. Provisioning is disabled
        // for now (see ModpackInstallService.ProvisionBaseAsync), so the preview would offer
        // a consent to an action that cannot run; the honest answer is a readable refusal,
        // and the pack stops being offered until another one is selected.
        // Nothing is fetched here: preparing a preview only reads the installation.
        if (!pendingPlan.CanInstall && pendingPlan.BaseFetchRequired && pendingPlan.CanFetch)
        {
            // A refusal taken before anything is read or written: the feature is off, so the
            // panel says "Close" and the pack keeps that answer.
            RefusePack("Catalog.InstallBaseFetchUnavailable", final: true);
            IsFailureOpen = true;
            return;
        }
        // PAK-146 review: a plan with a verified cache can only continue by preparing a package,
        // and that is off in this build (PackageMaterializer). Shown as a plan with one "Close":
        // asking again cannot repair it. The refused pack is then not offered for install again
        // until another pack (or game) is selected (see CanInstallButton). The panel names the plan
        // the page drew through its own key (never a raw code), and the words follow what the
        // prepare actually did: a plan already carrying the service's own reason was stopped after
        // reading, so the panel does not claim nothing was read or written.
        if (RefusePackageOnlyPlan()) return;
        // PAK-146: a plan without the cached base is a preview the user may accept to fetch
        // that build; a preview of a base Phaket cannot fetch is a readable failure.
        if (!pendingPlan.CanInstall && !pendingPlan.CanFetch)
        {
            // A base this build cannot fetch, or a pack refused over its own mods: both were
            // read before the answer, so neither becomes the pack's parked reason.
            InstallErrorKey = pendingPlan.BlockReason ?? pendingPlan.BaseFetchBlockReason ?? "Catalog.InstallPlanFailed";
            IsFailureFinal = IsDisabledFeature(InstallErrorKey);
            IsPlanOpen = false;
            IsFailureOpen = true;
            return;
        }
        IsPlanOpen = true;
    }

    // The prepare's own failure. Runs on the UI thread; a panel the user closed in the meantime
    // stays closed.
    private void ReportPreparedPlan(int generation, ModpackDefinition pack, GameCatalogItem preparedFor,
        Exception ex, CancellationTokenSource cancellation)
    {
        // A timeout has the same type as a stop, so it is asked about first: the page opened this
        // read itself, and a token nobody cancelled that answers with a cancel is that timeout.
        var timedOut = (ex is OperationCanceledException or TaskCanceledException) && !cancellation.IsCancellationRequested;
        // A stopped read answering late changes nothing, not even the flag of the read that owns
        // the page now (that one's own answer or stop ends it).
        if (generation != prepareGeneration || !ReferenceEquals(prepareCancellation, cancellation)) return;
        var key = timedOut ? "Catalog.InstallPlanFailed"
            : ex is PhaketException failure ? FailureKey(failure.Error.Code) : "Catalog.InstallPlanFailed";
        if (ex is not PhaketException)
            System.Diagnostics.Trace.TraceWarning("The modpack plan could not be prepared: {0}", ex);
        // A page that is closing answers to nobody: the read ends and never leaves the progress
        // it showed open.
        if (disposed)
        {
            if (IsPlanPreparing) CancelPrepare();
            EndPreparedRun();
            return;
        }
        // A read the user stopped is already answered by its stop: its own cancel (or the exception
        // that cancel raises) never replaces those words with a failure.
        if (cancellation.IsCancellationRequested)
        {
            EndPreparedRun();
            return;
        }
        // A stop of the run this page held (its progress gate was closed with it) already answered
        // this read: no failure opens over that panel.
        if (runStopped && !IsProgressOpen)
        {
            EndPreparedRun();
            return;
        }
        try
        {
            // An answer about a pack or game the page no longer shows is nobody's failure: only the
            // read that is still the current question may open the panel.
            if (!ReferenceEquals(SelectedPack, pack) || !ReferenceEquals(Game, preparedFor)
                || !IsPlanPreparing) return;
            IsPlanPreparing = false;
            // The progress gate is the answer's too: it closes with the read, as the install's does
            // (the run that owns it is over, so nothing should still look busy on the page).
            IsProgressOpen = false;
            // The new question is not the previous answer: a failure of this read never shows over it.
            pendingPlan = null;
            InstallPlanWarnings.Clear();
            InstallErrorKey = key;
            IsFailureFinal = IsDisabledFeature(key);
            IsFailureOpen = true;
        }
        finally
        {
            // The read ends here whatever it answered: a stale answer must not leave the page
            // preparing forever, but a later read's own flag (a newer generation) is not touched.
            if (generation == prepareGeneration && ReferenceEquals(prepareCancellation, cancellation)) EndPreparedRun();
        }
    }

    // PAK-148: a plan this build can only finish by preparing a package is refused here, before
    // its confirmation and before any install. The sentence is the same fact in both cases - the
    // feature is off, so the plan's installs are not offered - and it never claims the pack was
    // not read: the "InstallPackageUnavailable" words own what a run may have staged. Asking again
    // cannot prepare anything either way: the plan was read already, so the panel offers "Close".
    // A plan that was read (IsUntouched false) names its own reason in the panel, exactly as the
    // panel that stops over its own mods does. The engine's raw code is never a detail: it names no
    // key a user could read, and a final answer is "Close" only, so nothing there could retry it.
    private bool RefusePackageOnlyPlan()
    {
        if (pendingPlan is not { } plan || !IsPackagePreparationOnly(plan)) return false;
        bool untouched = IsUntouched(plan);
        // The engine's own refusal is the panel's key itself, never a second "reason" line under it.
        var reason = !untouched && plan.BlockReason != PackageMaterializer.DisabledCode
            && IsPanelReason(plan.BlockReason) ? plan.BlockReason : null;
        RefusePack("Catalog.InstallPackageUnavailable", reason, final: true);
        IsFailureOpen = true;
        return true;
    }

    // A reason the panel can draw: a key, either the page's own ("Catalog.") or Core's (mapped by
    // MapInstallError to a key the panel has). Anything else would be drawn as raw text.
    private static bool IsPanelReason(string? reason) =>
        reason is not null && (reason.StartsWith("Catalog.", StringComparison.Ordinal)
            || MapInstallError(reason).StartsWith("Catalog.", StringComparison.Ordinal));

    // The panel's label and the failure sentence switch together: both are read from the same fact.
    private void InstallErrorFinal(bool final)
    {
        IsFailureFinal = final;
        OnPropertyChanged(nameof(InstallErrorText));
    }

    private static ModpackMod? FirstNexusItemWithoutArchive(ModpackDefinition pack) =>
        pack.Items.FirstOrDefault(item => item.Enabled && item.Source == "nexus" &&
            !NexusManualViewModel.IsValidArchive(item.ManualPath));

    // A plan this build can only carry out by preparing a package is refused with the package
    // words and its install is no longer offered. The fact is the package tree itself: every plan
    // ModpackInstallService finalizes names one (also a plan blocked over its own mods, which the
    // service already read and staged before it answered), while a plan the service refused
    // outright (empty, mismatched, missing game, unverified or missing base) has the plain
    // constructor. A plan blocked over its own mods still answered only AFTER reading the catalog
    // and the pack's archives, so the panel then uses that plan's own reason (see IsUntouched)
    // instead of claiming nothing was read or written. The engine's own refusal
    // (PACKAGE_MATERIALIZATION_DISABLED) names no tree at all: it stops before planning, so the code
    // itself is the fact - otherwise the page would localise it as a missing key.
    // shortcut: mirrors ModpackInstallService's package-only decision; drop it with the re-enable.
    private static bool IsPackagePreparationOnly(ModpackInstallPlan plan) =>
        !plan.BaseFetchRequired && (plan.PackageGameRoot is not null && plan.VanillaCacheDirectory is not null
            || plan.BlockReason == PackageMaterializer.DisabledCode);

    // A plan says it has nothing left to prepare only when every step it carries is the fixed
    // reading list ("Catalog.Prepare" is the one entry a host may add for its own work). A plan the
    // service finalized after reading does not qualify, so this fact is about the plan alone.
    private static bool IsUntouched(ModpackInstallPlan plan) =>
        !plan.ReadyForExecution && plan.SourcePlan is null && plan.Preparations.Count == 0
        && plan.Steps.All(step => step is "Catalog.PlanCheck" or "Catalog.PlanDownload" or "Catalog.PlanRestore"
            or "Catalog.PlanPrepare" or "Catalog.Prepare");

    // A pack this build refuses stops being offered for install until another one is selected, and
    // keeps its reason where the decision was made, so a later entry shows the same answer. The
    // final/retry decision is the refusal's, so it travels with it instead of staying behind with a
    // previous run's reason.
    private void RefusePack(string key, string? detail = null, bool final = false)
    {
        pendingPlan = null;
        IsPlanOpen = false;
        InstallPlanWarnings.Clear();
        // The reason is stored before anything is told about it: the refusal panel (or the details
        // of the choice it was made for) must never read the previous reason from these fields.
        materializationRefusedPack = SelectedPack;
        materializationRefusedGame = Game;
        materializationRefusedKey = key;
        materializationRefusedDetail = detail;
        // The panel takes the reason's own words from the same pair, so neither field lags behind.
        InstallErrorKey = key;
        InstallErrorDetail = detail;
        OnPropertyChanged(nameof(CanInstallButton));
        OnPropertyChanged(nameof(IsInstallRefused));
        OnPropertyChanged(nameof(ReadyTitle));
        OnPropertyChanged(nameof(ReadyDescription));
        OnPropertyChanged(nameof(PlanSteps));
        RefreshPlanState();
        InstallErrorFinal(final);
    }

    private void OpenNexusPicker(ModpackMod item)
    {
        pendingNexusItem = item;
        InstallErrorKey = null;
        IsFailureOpen = false;
        var picker = new NexusManualViewModel
        {
            Url = item.Link ?? "",
            Name = item.Name,
            PinnedVersion = item.Version,
        };
        picker.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(NexusManualViewModel.Result) && picker.Result is { } picked) ResolveNexusArchive(picked);
        };
        NexusPicker = picker;
        IsNexusPickerOpen = true;
    }

    private void ResolveNexusArchive(NexusManualPickResult picked)
    {
        if (!IsNexusPickerOpen || pendingNexusItem is null) return;
        // Only the path the user just chose is stored; the package definition keeps nothing of it.
        pendingNexusItem.ManualPath = picked.LocalArchivePath;
        CloseNexusPicker();
        _ = StartInstallAsync();
    }

    private void CloseNexusPicker()
    {
        IsNexusPickerOpen = false;
        NexusPicker = null;
        pendingNexusItem = null;
    }

    [RelayCommand]
    private void CancelNexusPicker()
    {
        CloseNexusPicker();
        // A cancelled pick leaves the pack untouched: no plan, no profile, and the reason on screen.
        InstallErrorKey = "Catalog.NexusArchiveSkipped";
        IsFailureOpen = true;
    }

    [RelayCommand]
    private void CancelPlan()
    {
        // The stop of anything this page holds answers first (its token) and says only the stop
        // the user made: no late answer of that run writes over these words.
        if (IsRunCancelled(InstallErrorKey) || !IsInstallRunning)
        {
            installCancellation?.Cancel();
        }
        // The stop's words are written here, where the user made them: a service that ignores its
        // token (or answers a stop by returning) cannot turn the stop into a success. A stop
        // already written (by the failure panel's own button) is never said twice, and the run
        // keeps the page busy until it really ended (see StopRun).
        if (!IsRunCancelled(InstallErrorKey)) StopRun(replacedByChoice: false);
        IsPlanOpen = false;
        // A prepare that is still reading is answered to nobody: its late plan does not reopen the
        // gate the user just closed (see ApplyPreparedPlan), and its token stops the read itself.
        // A read that already ended (its plan is on screen) leaves the gate it opened alone.
        CancelPrepare();
        pendingPlan = null;
        InstallPlanWarnings.Clear();
        // Nothing was fetched and the tree was not touched: refusing either gate leaves every
        // file as it was.
        RefreshPlanState();
    }

    private void ShowPlan(ModpackInstallPlan plan)
    {
        pendingPlan = plan;
        RefreshInstallWarnings();
        OnPropertyChanged(nameof(PlanSteps));
        RefreshPlanState();
    }

    private void RefreshPlanState()
    {
        OnPropertyChanged(nameof(BaseFetchNotice));
        OnPropertyChanged(nameof(HasBaseFetchNotice));
        OnPropertyChanged(nameof(PlanConfirmLabel));
        OnPropertyChanged(nameof(CanConfirmPlan));
    }

    // The failure panel's label follows its reason; a localized switch must re-read it and so must
    // the final/retry decision.
    partial void OnInstallErrorKeyChanged(string? value)
    {
        OnPropertyChanged(nameof(InstallErrorText));
        OnPropertyChanged(nameof(FailureCode));
        NotifyFailureAction();
    }
    partial void OnInstallErrorDetailChanged(string? value)
    {
        OnPropertyChanged(nameof(InstallErrorText));
        OnPropertyChanged(nameof(FailureCode));
    }

    // The two features off in this build: downloading a game version, and materializing a package.
    // Both are final for the user (no other cause to repair), and they are never the same words.
    private static bool IsDisabledFeature(string error) =>
        error == PackageMaterializer.DisabledCode || error == "Catalog.InstallBaseFetchUnavailable"
        || error == "Catalog.InstallPackageUnavailable";

    // The failure a run that the user stopped leaves behind: the same words as pressing "Cancel" on
    // the plan gate, and never a "retry" panel (asking again would start what was just stopped).
    private static bool IsRunCancelled(string? errorKey) =>
        errorKey is "Catalog.InstallCancelled" or "Catalog.InstallBaseFetchCancelled";

    private static bool IsRunCancelled(Exception ex) =>
        ex is OperationCanceledException or TaskCanceledException;

    private static string FailureKey(string error) => error == PackageMaterializer.DisabledCode
        ? "Catalog.InstallPackageUnavailable" : MapInstallError(error);

    // PAK-146 review: two questions, never one. First consent fetches exactly the previewed
    // build into the shared cache and returns the full plan; that plan is then shown for its own
    // consent, and only that second consent writes the package tree.
    [RelayCommand]
    private async Task ConfirmInstallAsync()
    {
        var pack = SelectedPack;
        var startedFor = Game;
        if (pendingPlan is null || pack is null || startedFor is null || !CanConfirmPlan) return;
        // A stopped run still holds the page until it really ended (see StopRun): a confirmation
        // never starts beside one that may still be writing.
        if (IsInstallRunning || IsPlanPreparing) return;
        if (pendingPlan.BaseFetchRequired)
        {
            await FetchBaseAsync(pendingPlan, pack, startedFor);
            return;
        }
        // PAK-149 review: a run this page still holds but no longer waits for (its answer or end
        // already closed it) is replaced here; a run that really is open refuses this one.
        if (!TryReplaceRun()) return;
        var plan = pendingPlan;
        IsPlanOpen = false;
        IsProgressOpen = true;
        IsInstallRunning = true;
        InstallProgress = 0;
        OnPropertyChanged(nameof(ProgressDescription));
        InstallErrorKey = null;
        InstallErrorDetail = null;
        IsFailureFinal = false;
        IsBaseFetchRunning = false;
        runStopped = false;
        installException = null;
        var cancellation = installCancellation = new CancellationTokenSource();
        installPack = pack;
        installGame = startedFor;
        installPlan = plan;
        try
        {
            var progress = new Progress<double>(value => InstallProgress = Math.Clamp(value * 100, 0, 100));
            var result = await installer.InstallAsync(startedFor, pack, plan, progress, cancellation.Token);
            // The service may answer on a thread pool thread; the page lives on the UI thread.
            await OnUiThreadAsync(() =>
            {
                // The run the page holds is the only one whose answer counts: a replacement run (one
                // that started because this one was stopped) owns the page now, and its reason stays.
                // A stopped run (its token cancelled) answers to nobody: the stop's words stay, and
                // its late success writes nothing - not the store, not the status line, not the plan.
                if (!RunOwnsThePage(cancellation)) return;
                // PAK-149 review: a stopped run (the user's stop, or another pack/game chosen) writes
                // nothing at all - no store record, no panel, no plan, not even a success of a pack
                // that finished writing. Only its own end (FinishRun) releases the page.
                if (runStopped) return;
                // The choice changed while the service worked: this answer is about the previous
                // pack, so it writes nothing into the new one's page (which may well show its own
                // failure by now) and saves the captured pack only.
                if (!ReferenceEquals(SelectedPack, pack) || !ReferenceEquals(Game, startedFor))
                {
                    if (result.Success) SaveInstalledPack(pack, touchedPack: false);
                    return;
                }
                if (!result.Success)
                {
                    InstallErrorKey = result.Error is { } error ? FailureKey(error) : "Catalog.InstallFailed";
                    IsFailureFinal = result.Error is { } refused && IsDisabledFeature(refused);
                    IsProgressOpen = false;
                    // The plan is still valid and still consented to nothing: keeping it lets the
                    // user retry that same plan instead of planning the whole pack again.
                    pendingPlan = plan;
                    IsFailureOpen = true;
                    return;
                }
                IsProgressOpen = false;
                SaveInstalledPack(pack, touchedPack: true);
            });
        }
        catch (Exception ex)
        {
            installException = ex;
            await OnUiThreadAsync(() => ReportRunFailure(plan, baseFetch: false, ex, cancellation));
        }
        // The run ends on whatever thread the service answered on, and that thread may be the one
        // the UI loop waits for: the last state is published from here, then queued for the page.
        finally { await EndRunAsync(cancellation); }
    }

    // The answer of a run the page is still busy with, on the page it was started on: a stop already
    // recorded (by CloseFailure or CancelPlan) and a page that is gone answer to nobody, so they
    // never turn a stop into a failure, a retry or a success the user never asked for.
    private bool RunOwnsThePage(CancellationTokenSource cancellation) =>
        !disposed && ReferenceEquals(installCancellation, cancellation);

    // A success writes the pack the run was started for, never the pack selected by the time the
    // service answered. Runs on the UI thread. A stopped run never reaches this method (see
    // StopRun); `touchedPack` only tells whether the page's conversation with the user says so.
    private void SaveInstalledPack(ModpackDefinition pack, bool touchedPack)
    {
        var saved = true;
        var id = PersistedPackId(pack);
        try
        {
            store.Save(new ModpackDefinition
            {
                Id = id,
                Name = pack.Name, Author = pack.Author, Version = pack.Version,
                GameId = pack.GameId, Description = pack.Description,
                Items = pack.Items.Select(item => new ModpackMod
                {
                    Name = item.Name, Version = item.Version, Source = item.Source, Required = item.Required, Enabled = item.Enabled,
                    Dependencies = [.. item.Dependencies], ModId = item.ModId, Repository = item.Repository,
                    Tag = item.Tag, AssetId = item.AssetId, Sha256 = item.Sha256, Link = item.Link, ManualPath = item.ManualPath
                }).ToList()
            });
        }
        catch (Exception) { saved = false; }
        ReloadLocal();
        // A choice the page no longer shows cannot be told about it: the store and the local list
        // still changed, and no status line is written over that choice's own run.
        if (!touchedPack) return;
        // The pack this method saved did not reach the store when it was written: the page may not
        // say it is installed, only what of it happened (see Catalog.InstallSuccessNotSaved).
        var written = saved ? "Catalog.InstallSuccess" : "Catalog.InstallSuccessNotSaved";
        OnPropertyChanged(nameof(IsProfileReady));
        OnPropertyChanged(nameof(CanInstall));
        OnPropertyChanged(nameof(CanInstallButton));
        OnPropertyChanged(nameof(IsInstallRefused));
        OnPropertyChanged(nameof(CanPlay));
        OnPropertyChanged(nameof(ShowPlayUnavailable));
        OnPropertyChanged(nameof(InstallActionLabel));
        // A page now showing another choice (or none) is not told about this install: only the
        // store and the local list change for it.
        if (!ReferenceEquals(SelectedPack, pack) || !ReferenceEquals(Game, installGame)) return;
        // A key: the page draws it through LocKeyConverter, never as its own text.
        StatusKey = written;
        pendingPlan = null;
        if (saved)
        {
            DonePackName = pack.Name;
            IsDoneOpen = true;
        }
    }

    // The page lives on the UI thread and a run may resume on a pool thread: every change the
    // service's answer causes is applied where the page reads it. A change never blocks the run —
    // a loop that is waiting for this run would not pump, and the run's last step is EndRunAsync.
    private static Task OnUiThreadAsync(Action action)
    {
        if (Dispatcher.UIThread.CheckAccess()) action();
        else Dispatcher.UIThread.Post(action);
        return Task.CompletedTask;
    }

    // The last step of a run. On the UI thread the run is finished here directly (the loop may be
    // waiting for it, so it is never queued); otherwise the change is handed to the loop, and a
    // test may pump the loop to observe it, exactly as the page does. A stopped run's queued answer
    // (it writes nothing, see ConfirmInstallAsync) gets one more turn of the loop here, so the
    // review that drops it still lands before this run ends.
    private async Task EndRunAsync(CancellationTokenSource cancellation)
    {
        if (Dispatcher.UIThread.CheckAccess())
        {
            FinishRun(cancellation);
            if (cancellation.IsCancellationRequested && RunOwnsThePage(cancellation))
                await Dispatcher.UIThread.InvokeAsync(() => { });
            else return;
        }
        await Dispatcher.UIThread.InvokeAsync(() => FinishRun(cancellation));
    }

    // A run's ending that is not a success: a stop the user asked for (by closing the gate) keeps
    // its own reason and no retry, a timeout of a token nobody cancelled is a failure to retry.
    // The words belong to the choice the run was started for: another choice (or a closed page) is
    // not told them, and a stop already written by its own command is not written again.
    private void ReportRunFailure(ModpackInstallPlan? plan, bool baseFetch, Exception ex, CancellationTokenSource cancellation)
    {
        if (!ReferenceEquals(installCancellation, cancellation)) return;
        if (disposed || !ReferenceEquals(SelectedPack, installPack) || !ReferenceEquals(Game, installGame)) return;
        if (IsRunCancelled(InstallErrorKey)) return;
        // A stopped run's exception is that run's own end, never a new failure of the page: its
        // stop is already written, and a service that ignores its token cannot replace it.
        if (runStopped) return;
        // HttpClient reports its own timeout as TaskCanceledException while the run's token is still
        // live: that is a failed connection, never the words that say the user stopped it.
        if (cancellation.IsCancellationRequested) ReportCancelled(plan, baseFetch);
        else ReportFailed(plan, baseFetch, IsRunCancelled(ex));
    }

    private void ReportFailed(ModpackInstallPlan? plan, bool baseFetch, bool timedOut = false)
    {
        pendingPlan = plan;
        InstallErrorKey = baseFetch ? "Catalog.InstallBaseFetchFailed" : "Catalog.InstallFailed";
        InstallErrorDetail = null;
        IsFailureFinal = false;
        IsProgressOpen = false;
        IsFailureOpen = true;
        OnPropertyChanged(nameof(ProgressDescription));
        if (!timedOut) System.Diagnostics.Trace.TraceWarning("The modpack run failed while the page still waited for it");
    }

    // How a stopped run ends: the progress gate is gone, the plan stays where the stop happened
    // (the same answer as the plan gate's own "Cancel"), and the reason is the stop itself. It is
    // final: "Retry" would start the very run the user just stopped.
    private void ReportCancelled(ModpackInstallPlan? plan, bool baseFetch)
    {
        OnPropertyChanged(nameof(ProgressDescription));
        pendingPlan = plan;
        InstallErrorKey = baseFetch ? "Catalog.InstallBaseFetchCancelled" : "Catalog.InstallCancelled";
        InstallErrorDetail = null;
        IsFailureFinal = true;
        IsProgressOpen = false;
        IsFailureOpen = true;
    }

    // The first consent. Only the base goes into the shared cache here; the plan that comes back
    // is shown for its own consent and nothing of the pack is written before it.
    private async Task FetchBaseAsync(ModpackInstallPlan preview, ModpackDefinition pack, GameCatalogItem startedFor)
    {
        materializationRefusedPack = null;
        materializationRefusedKey = null;
        materializationRefusedDetail = null;
        // The same replacement rule as the install (see ConfirmInstallAsync): only a run that
        // really is still open refuses this one. It is read before this run sets its own state.
        if (!TryReplaceRun()) return;
        IsPlanOpen = false;
        IsProgressOpen = true;
        IsInstallRunning = true;
        InstallProgress = 0;
        OnPropertyChanged(nameof(ProgressDescription));
        InstallErrorKey = null;
        InstallErrorDetail = null;
        IsFailureFinal = false;
        IsBaseFetchRunning = true;
        runStopped = false;
        installException = null;
        var cancellation = installCancellation = new CancellationTokenSource();
        installPack = pack;
        installGame = startedFor;
        installPlan = preview;
        try
        {
            var result = await installer.InstallAsync(startedFor, pack, preview, cancellationToken: cancellation.Token);
            await OnUiThreadAsync(() =>
            {
                // The page holds only this run's answer, and only for the choice it was started for
                // (a page that is closing answers to nobody).
                if (!RunOwnsThePage(cancellation)) return;
                // A stopped fetch answers to nobody either: the stop's words stay and no plan opens.
                if (runStopped) return;
                if (!ReferenceEquals(SelectedPack, pack) || !ReferenceEquals(Game, startedFor)) return;
                if (!result.Success)
                {
                    InstallErrorKey = result.Error is { } error ? FailureKey(error) : "Catalog.InstallBaseFetchFailed";
                    IsFailureFinal = result.Error is { } refused && IsDisabledFeature(refused);
                    // The preview is kept as it was: it named a build that is still not in the cache,
                    // so the same gate can be offered again without planning a different one.
                    pendingPlan = preview;
                    IsProgressOpen = false;
                    IsFailureOpen = true;
                    return;
                }
                IsProgressOpen = false;
                if (result.Plan is not { } fetched)
                {
                    pendingPlan = null;
                    InstallErrorKey = "Catalog.InstallPlanFailed";
                    IsFailureOpen = true;
                    return;
                }
                // The base is verified now: the full plan is a separate question with its own writes.
                ShowPlan(fetched);
                IsPlanOpen = true;
            });
        }
        catch (Exception ex)
        {
            installException = ex;
            await OnUiThreadAsync(() => ReportRunFailure(preview, baseFetch: true, ex, cancellation));
        }
        // The run ends on whatever thread the service answered on, and that thread may be the one
        // the UI loop waits for: the last state is published from here, then queued for the page.
        finally { await EndRunAsync(cancellation); }
    }

    // One run at a time: the view model holds its token while it works, and closing a gate cancels
    // that very run. Its progress gate closes with the stop itself, never here, so this step only
    // publishes the last change of the run that really ended: a stopped run frees the page now.
    // A stopped run writes nothing here and is never restarted: its stop's words stay, and only
    // its end releases the busy flag (see StopRun).
    private void FinishRun(CancellationTokenSource cancellation)
    {
        // A run this page no longer waits for: its own end writes nothing over the run that holds
        // the page now, and it only releases its own token.
        if (!ReferenceEquals(installCancellation, cancellation))
        {
            cancellation.Dispose();
            return;
        }
        // A run that never reached its answer and threw: before any stop the service's own failure
        // is the page's answer. A stopped run's exception is the stop's own end and says nothing new.
        if (!runStopped && installException is not null && !IsRunCancelled(InstallErrorKey))
        {
            InstallErrorKey = installException is PhaketException failure ? FailureKey(failure.Error.Code) : "Catalog.InstallFailed";
            IsFailureFinal = installException is PhaketException refused && IsDisabledFeature(InstallErrorKey);
            IsFailureOpen = true;
        }
        installCancellation = null;
        IsBaseFetchRunning = false;
        IsInstallRunning = false;
        installPack = null;
        installGame = null;
        installPlan = null;
        runStopped = false;
        installException = null;
        IsProgressOpen = false;
        cancellation.Dispose();
    }

    // A run of this page that an answer or the service's own end already closed (or one that never
    // started a call): the page keeps it only until the next entry replaces it. A cancelled run
    // that never answered stays open (`return false` above), so it is never replaced by a new run
    // that would then write beside it - not by a confirmation, and not by a new plan either.
    private bool TryReplaceRun()
    {
        if (installCancellation is { } open && !open.IsCancellationRequested) return false;
        if (installCancellation is { } ended) discardedRuns.Add(ended);
        installCancellation?.Cancel();
        installCancellation = null;
        IsInstallRunning = false;
        IsBaseFetchRunning = false;
        runStopped = true;
        installException = null;
        // The runs set aside are over as far as the page can tell: their tokens are released.
        FinishReplacedRuns(discardedRuns);
        return true;
    }

    // A replaced run ends after the run that replaced it: the replacement disposes it here, so a
    // service that never answers does not leak its token.
    private readonly List<CancellationTokenSource> discardedRuns = [];

    private static void FinishReplacedRuns(List<CancellationTokenSource> replaced)
    {
        foreach (var run in replaced) run.Dispose();
        replaced.Clear();
    }

    private static string MapInstallError(string error) => error switch
    {
        ErrorCodes.ArchiveFormatUnsupported => "Catalog.InstallArchiveUnsupported",
        ErrorCodes.ArtifactHashMismatch => "Catalog.InstallHashMismatch",
        ErrorCodes.ArtifactSizeMismatch => "Catalog.InstallSizeMismatch",
        ErrorCodes.ModSourceHostNotAllowed => "Catalog.InstallHostNotAllowed",
        ErrorCodes.ArtifactDownloadUnavailable => "Catalog.InstallPinnedAssetUnavailable",
        // PAK-97: a blocked full×dll pair carries Core's own bilingual message.
        ErrorCodes.ModCompatibilityBlocked => ErrorCodes.ModCompatibilityBlocked,
        _ => error.StartsWith("Catalog.", StringComparison.Ordinal) ? error : "Catalog.InstallFailed"
    };

    // The panel's own button carries the label it draws, always: "Close" for a final answer closes
    // the panel, "Close" for a stopped run drops it, and "Retry" asks again. It is offered while
    // the panel is drawn; the body still decides what may actually start.
    private bool CanRetryInstall => !disposed && IsFailureOpen;

    // Asking again never bypasses a gate: whatever is pending is decided by ConfirmInstall's own
    // guard, and everything else goes back through StartInstall, which parks a refused pack instead
    // of planning (and reading) it once more.
    [RelayCommand(CanExecute = nameof(CanRetryInstall))]
    private async Task RetryInstallAsync()
    {
        // A pack this build refused is never asked again, panel drawn or not: only closed.
        if (!IsFailureOpen && IsSelectedPackRefused)
        {
            CloseFailure();
            return;
        }
        // PAK-149 review: a final answer ("Close") is never a retry - the button only closes its
        // panel, so no run is started behind that label, and a refusal's own words stay the pack's.
        // That holds for a run whose stop is still open too: "Close" closes the panel, and the
        // busy flag stays until that run really ended.
        if (IsFailureFinal)
        {
            CloseFailure();
            return;
        }
        // A stopped run has not ended: nothing starts beside it (see TryReplaceRun), so the panel
        // is only closed - and its answer opens nothing (see CloseFailure) - while the busy fact
        // keeps the run's own end.
        if (IsInstallRunning)
        {
            CloseFailure();
            return;
        }
        // A plan is only confirmed again from its own failure panel; an open plan gate is the
        // user's to confirm, never this button's.
        bool fromPanel = IsFailureOpen;
        IsFailureOpen = false;
        if (pendingPlan is null) await StartInstallAsync();
        else if (fromPanel) await ConfirmInstallAsync();
    }

    // Closing the panel drops the plan and the reason it named. A refused pack stays refused and
    // keeps the words that stopped it (see ReadyRefusedDescription); while a run is still working,
    // its token is cancelled first so the panel is not closed over a run nobody can see.
    // PAK-149 review: the final close closes the panel whether or not the stopped run is still
    // running; it never restarts it, and the busy fact keeps its own end (see FinishRun).
    [RelayCommand]
    private void CloseFailure()
    {
        // A run still working is stopped here; one already stopped only has its panel closed
        // (the stop's words were said, and the busy flag stays until that run really ends).
        if (IsInstallRunning && !runStopped)
        {
            // The stop's own reason is recorded here, where the user made it: the run only ends the
            // page state afterwards, so a service that answers instead of throwing cannot turn the
            // stop into a failure, a retry or a success the user never asked for.
            // The panel this command closes first clears the reason the last one left, so the stop
            // itself is what the page holds (StopRun -> ReportCancelled reopens the panel with it).
            InstallErrorKey = null;
            InstallErrorDetail = null;
            IsFailureFinal = false;
            StopRun(replacedByChoice: false);
            // The answer of that run opens nothing either (see ApplyPreparedPlan): the flag names
            // the run the page held at this stop, so it outlives the panel that said so (FinishRun
            // clears it).
            StopTheRead();
            IsProgressOpen = false;
            RefreshPlanState();
            return;
        }
        IsFailureOpen = false;
        // A prepare still reading is stopped the same way (its token stops the read too, so its
        // late answer neither opens a gate nor a failure this command already closed); closing
        // the panel also closes the progress that read still shows.
        if (IsPlanPreparing)
        {
            CancelPrepare();
            IsProgressOpen = false;
        }
        pendingPlan = null;
        InstallErrorDetail = null;
        InstallErrorKey = null;
        IsFailureFinal = false;
        RefreshPlanState();
    }
}
