using System.Collections.ObjectModel;
using System.Diagnostics;
using System.Globalization;
using System.Security.Cryptography;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Phaket.Services;
using Phaket.Core.Accounts;
using Phaket.Core.Nexus;
using Phaket.Core.Tools;

namespace Phaket.ViewModels;

public partial class SettingsViewModel : ViewModelBase, IDisposable
{
    // PAK-147: every sentence of the Nexus section that outlives its request is held by key and
    // recomputed from the data the request returned, never by re-formating a string that was already
    // translated: a switch re-labels free/premium, account, limits and the OAuth notice, and a status
    // the user cleared stays cleared (the entry is dropped, not rewritten on the next switch).
    private sealed record NexusTexts(string? StatusKey = null, string? OAuthKey = null);
    internal static string DefaultSettingsPath => Path.Combine(Phaket.Core.AppPaths.Config, "settings.json");

    internal static string DefaultSecretDirectory => Phaket.Core.AppPaths.Config;

    // Secret keys are the base names of the protected account blobs (see TokenProtector),
    // plus the Steam install sign-in, which is stored under its own key (PAK-60).
    // "steam-apikey" is no longer written anywhere (the local Steam library needs no key);
    // it stays in the list so deleting secrets also clears it from existing installs.
    // The device key is a secret too: deleting it makes Phaket generate a new device identity.
    private static readonly IReadOnlyList<string> DefaultSecretKeys =
        ["epic", "steam", "itch", "account", "steam-apikey", SteamCredentialStore.SecretKey,
        NexusApiKeyStore.SecretKey, NexusApiKeyStore.OAuthTokensSecretKey, DeviceKeyStore.SecretKey];

    // Test seam: active store, its directory, key list, provider label and migration entry point.
    internal sealed record SecretStoreSeam(
        ISecretStore Store,
        string SecretDirectory,
        IReadOnlyList<string>? Keys = null,
        string? Provider = null,
        Func<IReadOnlyList<string>, CancellationToken, Task>? Migrate = null);

    private readonly string settingsPath;
    private readonly string secretDirectory;
    private readonly IReadOnlyList<string> secretKeys;
    private readonly Func<IReadOnlyList<string>, CancellationToken, Task> migrateSecrets;
    private readonly INexusService nexus;
    private readonly UpdateService updates;
    private ISecretStore activeStore;
    // PAK-147: one token for the life of the page. Dispose cancels every request the page started and
    // a continuation that lands afterwards checks it before writing, so a closed Settings page never
    // rewrites its state (SecretMigration's own consent file is written by the service, not here).
    private readonly CancellationTokenSource lifetime = new();
    private bool disposed;

    // Last address written to settings.json; typing an invalid one must not corrupt the file.
    private string persistedEndpoint;

    [ObservableProperty] private string catalogEndpoint = CatalogSettings.DefaultEndpoint;
    [ObservableProperty] private string catalogEndpointStatus = "";
    [ObservableProperty] private string secretProvider = "";
    [ObservableProperty] private string secretStateText = "";
    [ObservableProperty] private string secretHintText = "";
    [ObservableProperty] private string secretStatusText = "";
    [ObservableProperty, NotifyPropertyChangedFor(nameof(ShowTechnicalSections))] private bool needsMigration;

    [ObservableProperty, NotifyCanExecuteChangedFor(nameof(MigrateSecretsCommand))]
    private bool migrationConsent;

    [ObservableProperty] private bool fallbackConsent;
    [ObservableProperty] private string fallbackPassword = "";

    [ObservableProperty, NotifyCanExecuteChangedFor(nameof(DeleteSecretsCommand))]
    private bool confirmDelete;

    [ObservableProperty, NotifyCanExecuteChangedFor(nameof(MigrateSecretsCommand)),
     NotifyCanExecuteChangedFor(nameof(DeleteSecretsCommand)), NotifyCanExecuteChangedFor(nameof(UnlockFallbackCommand)),
     NotifyCanExecuteChangedFor(nameof(RefreshStatusCommand))]
    private bool secretsBusy;

    // Nexus (PAK-117): the API key is validated against validate.json and only ever
    // written to the platform secret store; the input is cleared right after saving.
    [ObservableProperty] private string nexusApiKey = "";
    [ObservableProperty] private string nexusStatusText = "";
    [ObservableProperty] private string nexusAccountText = "";
    [ObservableProperty] private string nexusPremiumText = "";
    [ObservableProperty] private string nexusLimitsText = "";

    [ObservableProperty, NotifyCanExecuteChangedFor(nameof(CheckNexusKeyCommand)),
     NotifyCanExecuteChangedFor(nameof(DeleteNexusKeyCommand)), NotifyCanExecuteChangedFor(nameof(SignInNexusCommand)),
     NotifyCanExecuteChangedFor(nameof(SignOutNexusCommand))]
    private bool nexusBusy;

    [ObservableProperty] private string nexusClientId = NexusOAuthOptions.DefaultClientId;
    [ObservableProperty] private bool nexusSignedIn;
    [ObservableProperty] private string nexusOAuthStatusText = "";
    private bool nexusSessionChecked;
    // What the Nexus section shows once a request returned: the sentences are rebuilt from these
    // keys and data on every language switch, without asking Nexus again.
    private NexusTexts nexusTexts = new();
    private NexusUser? nexusUser;
    private NexusRateLimits? nexusLimits;

    // Aktualizacje (PAK-121): the channel preference lives in settings.json and the status
    // text is sourced from UpdateService; a dev build (not installed) is information, not an error.
    [ObservableProperty] private bool updateBetaChannel;
    [ObservableProperty] private string updateCurrentVersion = "";
    [ObservableProperty] private string updateStatusText = "";
    [ObservableProperty] private string updateSizeText = "";
    [ObservableProperty] private int updateProgress;

    [ObservableProperty, NotifyCanExecuteChangedFor(nameof(DownloadAndInstallUpdateCommand))]
    private bool updateAvailable;

    [ObservableProperty, NotifyCanExecuteChangedFor(nameof(CheckForAppUpdatesCommand)),
     NotifyCanExecuteChangedFor(nameof(DownloadAndInstallUpdateCommand))]
    private bool updateBusy;

    public ObservableCollection<string> Languages { get; } = [];
    // PAK-150: Recipe Studio, compatibility, the dependency graph and diagnostics are tools for
    // creators; the player's app hides them until this switch (settings.json "creatorMode") is on.
    [ObservableProperty] private bool creatorMode;
    partial void OnCreatorModeChanged(bool value)
    {
        Save();
        OnPropertyChanged(nameof(ShowTechnicalSections));
        if (!value && SelectedSection is "catalog" or "tools" || !ShowTechnicalSections && SelectedSection == "secrets") SelectedSection = "general";
    }
    // Catalog, tools and secrets are for creators; secrets still show when a migration waits.
    public bool ShowTechnicalSections => CreatorMode || NeedsMigration;
    [ObservableProperty] private string selectedSection = "general";
    public bool IsGeneralSection => SelectedSection == "general";
    public bool IsCatalogSection => SelectedSection == "catalog";
    public bool IsToolsSection => SelectedSection == "tools";
    public bool IsSecretsSection => SelectedSection == "secrets";
    public bool IsNexusSection => SelectedSection == "nexus";
    public bool IsUpdatesSection => SelectedSection == "updates";

    partial void OnSelectedSectionChanged(string value)
    {
        OnPropertyChanged(nameof(IsGeneralSection));
        OnPropertyChanged(nameof(IsCatalogSection));
        OnPropertyChanged(nameof(IsToolsSection));
        OnPropertyChanged(nameof(IsSecretsSection));
        OnPropertyChanged(nameof(IsNexusSection));
        OnPropertyChanged(nameof(IsUpdatesSection));
        // The secret store is read only when the section is opened, never in the background.
        if (value == "nexus" && !nexusSessionChecked) _ = RefreshNexusSessionAsync();
    }

    [RelayCommand]
    private void SelectSection(string? section)
    {
        if (section is "general" or "catalog" or "tools" or "secrets" or "nexus" or "updates") SelectedSection = section;
    }

    // Narzędzia: the version pins Core/Tools reads from settings.json, plus the
    // release list and a forced update check for each tool.
    public ToolSettingsSection Legendary { get; }
    public ToolSettingsSection Depot { get; }
    public ToolSettingsSection Aurelia { get; }

    internal string SettingsFile => settingsPath;

    // Wizard entry (PAK-133); wired by the shell, which owns the window that shows it.
    public OnboardingViewModel? Onboarding { get; set; }

    [RelayCommand]
    private void RunOnboarding() => Onboarding?.RestartCommand.Execute(null);

    [ObservableProperty]
    private string selectedLanguage = LocalizationService.Instance.CurrentLanguage;

    public SettingsViewModel(string? settingsPath = null)
        : this(settingsPath, null, null) { }

    // Test seam for the tools section: provider (fake HTTP), its download root and the settings path.
    internal sealed record ToolSeam(ToolProvider Provider, string ToolsRoot);

    internal SettingsViewModel(string? settingsPath, SecretStoreSeam? secrets, ToolSeam? toolSeam = null,
        INexusService? nexusService = null, Func<UpdateChannel, IUpdateSource>? updateSource = null)
    {
        this.settingsPath = settingsPath ?? DefaultSettingsPath;
        var toolProvider = toolSeam?.Provider ?? new ToolProvider();
        string toolsRoot = toolSeam?.ToolsRoot ?? Path.Combine(Phaket.Core.AppPaths.Config, "tools");
        persistedEndpoint = CatalogSettings.Load(this.settingsPath);
        CatalogEndpoint = persistedEndpoint;
        var seam = secrets ?? new SecretStoreSeam(SecretStoreFactory.Create(), DefaultSecretDirectory);
        activeStore = seam.Store;
        secretDirectory = seam.SecretDirectory;
        secretKeys = seam.Keys ?? DefaultSecretKeys;
        SecretProvider = seam.Provider ?? ProviderFor(activeStore);
        migrateSecrets = seam.Migrate ?? ((keys, ct) => SecretMigration.MigrateAllAsync(secretDirectory, keys, activeStore, ct));
        // The key store follows activeStore, so a session-only fallback unlock also covers Nexus.
        nexus = nexusService ?? new NexusService(new NexusApiKeyStore(() => activeStore),
            appDataRoot: Path.GetDirectoryName(Path.GetFullPath(this.settingsPath)));
        updates = new UpdateService(this.settingsPath, updateSource);
        updateBetaChannel = updates.Channel == UpdateChannel.Beta;
        UpdateCurrentVersion = updates.CurrentVersion;
        foreach (var language in LocalizationService.Instance.AvailableLanguages)
            Languages.Add(language);
        Legendary = new ToolSettingsSection(this, toolProvider, toolsRoot, "legendary");
        Depot = new ToolSettingsSection(this, toolProvider, toolsRoot, "depotdownloader");
        Aurelia = new ToolSettingsSection(this, toolProvider, toolsRoot, "aurelia");
        Load();
        nexus.ConfigureClientId(NexusClientId);
        StatusProbe = RunProbe(UpdateStatusAsync, lifetime.Token);
    }

    // The probe the constructor fired and nobody awaits: held so it can be read back, never cancelled
    // with the field, and finished by the same RunProbe that keeps its expected cancellation quiet.
    internal Task? StatusProbe { get; }

    // The Tools sections listen to the shared language service for the life of the window; this page
    // detaches from it too, so a closed page keeps none of it alive.
    public void Dispose()
    {
        if (disposed) return;
        disposed = true;
        lifetime.Cancel();
        Legendary.Dispose();
        Depot.Dispose();
        Aurelia.Dispose();
        DetachLanguage();
    }

    // A continuation of a request the page itself started (a sign-in, an update check) writes only
    // while the page is live; the token it awaited is already cancelled when Dispose ran first.
    private bool IsLive => !disposed && !lifetime.IsCancellationRequested;

    private static string ProviderFor(ISecretStore store) => store switch
    {
        LinuxLibsecretStore => "libsecret",
        WindowsDpapiStore => "DPAPI",
        ConsentFileStore => "consent-file",
        _ => "in-memory"
    };

    [RelayCommand]
    private void SaveCatalogEndpoint()
    {
        string endpoint = CatalogEndpoint.Trim();
        if (!CatalogSettings.IsValid(endpoint))
        {
            CatalogEndpointStatus = Loc("Settings.Catalog.Invalid");
            return;
        }
        CatalogEndpoint = endpoint;
        persistedEndpoint = endpoint;
        CatalogEndpointStatus = Save() ? Loc("Settings.Catalog.Saved") : Loc("Settings.Catalog.SaveFailed");
    }

    public bool HasCatalogEndpointStatus => !string.IsNullOrEmpty(CatalogEndpointStatus);
    partial void OnCatalogEndpointStatusChanged(string value) => OnPropertyChanged(nameof(HasCatalogEndpointStatus));

    public bool HasNexusStatus => !string.IsNullOrEmpty(NexusStatusText);
    public bool HasNexusAccount => !string.IsNullOrEmpty(NexusAccountText);
    public bool HasNexusLimits => !string.IsNullOrEmpty(NexusLimitsText);
    public bool HasNexusOAuthStatus => !string.IsNullOrEmpty(NexusOAuthStatusText);
    // A page that clears the notice (or any other write into the text) drops the stored key with it:
// a language switch can then never bring a cleared sentence back.
    partial void OnNexusStatusTextChanged(string value)
    {
        OnPropertyChanged(nameof(HasNexusStatus));
        if (value.Length == 0) nexusTexts = nexusTexts with { StatusKey = null };
    }
    partial void OnNexusAccountTextChanged(string value) => OnPropertyChanged(nameof(HasNexusAccount));
    partial void OnNexusLimitsTextChanged(string value) => OnPropertyChanged(nameof(HasNexusLimits));
    partial void OnNexusOAuthStatusTextChanged(string value) => OnPropertyChanged(nameof(HasNexusOAuthStatus));

    private bool CanRunNexus => !NexusBusy;

    // Preferred sign-in: OAuth2 authorization code + PKCE in the system browser.
    [RelayCommand(CanExecute = nameof(CanRunNexus))]
    private async Task SignInNexusAsync()
    {
        NexusBusy = true;
        ClearNexusStatus();
        SetNexusOAuthText("Settings.Nexus.OAuth.Waiting");
        try
        {
            Save();
            NexusKeyStatus status = await nexus.SignInAsync(NexusClientId.Trim(), lifetime.Token);
            if (disposed) return;
            NexusSignedIn = true;
            SetNexusOAuthText("Settings.Nexus.OAuth.SignedIn");
            ShowNexusAccount(status);
        }
        catch (NexusApiException ex)
        {
            if (!IsLive) return;
            SetNexusOAuthText(NexusMessages.KeyFor(ex.Code));
            NexusSignedIn = await HasNexusSessionAsync();
        }
        catch (SecretStoreException)
        {
            if (IsLive) SetNexusOAuthText("Nexus.Error.SecretStore");
            if (IsLive) NexusSignedIn = false;
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or InvalidOperationException)
        {
            if (IsLive) SetNexusOAuthText("Nexus.Error.Unavailable");
        }
        finally { if (!disposed) NexusBusy = false; }
    }

    [RelayCommand(CanExecute = nameof(CanRunNexus))]
    private async Task SignOutNexusAsync()
    {
        NexusBusy = true;
        try
        {
            await nexus.SignOutAsync(lifetime.Token);
            if (disposed) return;
            NexusSignedIn = false;
            SetNexusOAuthText("Settings.Nexus.OAuth.SignedOut");
            ClearNexusAccount();
            ClearNexusStatus();
        }
        catch (Exception ex) when (ex is NexusApiException or HttpRequestException or TaskCanceledException or InvalidOperationException or SecretStoreException)
        {
            if (IsLive) SetNexusOAuthText("Nexus.Error.Unavailable");
        }
        finally { if (!disposed) NexusBusy = false; }
    }

    internal async Task RefreshNexusSessionAsync()
    {
        nexusSessionChecked = true;
        bool signedIn = await HasNexusSessionAsync();
        // A closed page is not relabelled by the answer that arrived after its Dispose.
        if (disposed) return;
        NexusSignedIn = signedIn;
        if (NexusSignedIn) SetNexusOAuthText("Settings.Nexus.OAuth.SignedIn");
        else ClearNexusOAuthText();
    }

    private async Task<bool> HasNexusSessionAsync()
    {
        try { return await nexus.HasOAuthSessionAsync(lifetime.Token); }
        catch (Exception ex) when (ex is NexusApiException or InvalidOperationException) { return false; }
    }

    private void ShowNexusAccount(NexusKeyStatus status)
    {
        nexusUser = status.User;
        nexusLimits = status.Limits;
        NexusAccountText = LocalizedFormat("Settings.Nexus.Account", status.User.Name);
        // Free or premium is decided by the fresh answer and translated on every switch.
        OnPropertyChanged(nameof(NexusPremiumKey));
        NexusPremiumText = Loc(PremiumKey);
        NexusLimitsText = FormatLimits(status.Limits);
    }

    private void ShowNexusAccount(NexusUser user, NexusRateLimits limits)
    {
        nexusUser = user;
        nexusLimits = limits;
        NexusAccountText = LocalizedFormat("Settings.Nexus.Account", user.Name);
        OnPropertyChanged(nameof(NexusPremiumKey));
        NexusPremiumText = Loc(PremiumKey);
        NexusLimitsText = FormatLimits(limits);
    }

    private static string PremiumKeyOf(NexusUser user) => user.IsPremium ? "Settings.Nexus.Premium" : "Settings.Nexus.Free";

    // Exposed for a test and for a view that wants the class of the sentence.
    public string? NexusPremiumKey => nexusUser is { } user ? PremiumKeyOf(user) : null;
    private string PremiumKey => nexusUser is { } user ? PremiumKeyOf(user) : "Settings.Nexus.Free";

    private void ClearNexusAccount()
    {
        nexusUser = null;
        nexusLimits = null;
        NexusAccountText = "";
        NexusPremiumText = "";
        NexusLimitsText = "";
    }

    // The API key stays as the fallback when OAuth is unavailable or not set up.
    [RelayCommand(CanExecute = nameof(CanRunNexus))]
    private async Task CheckNexusKeyAsync()
    {
        NexusBusy = true;
        // What the user sees before this request is not part of it: the watcher is armed after the
        // opening clear, so an empty write from here on is the user clearing the notice.
        string typed = NexusApiKey.Trim();
        // Cleared through the notifying property: the page's own watcher below is not armed yet, and a
        // binding that shows the notice must see the clear like any other write (no field-only write).
        ClearNexusStatus();
        var clearedDuringCheck = false;
        void WatchStatus(object? _, System.ComponentModel.PropertyChangedEventArgs e)
        {
            // An empty write after the opening clear can only be the user clearing the notice.
            if (e.PropertyName == nameof(NexusStatusText) && NexusStatusText.Length == 0) clearedDuringCheck = true;
        }
        PropertyChanged += WatchStatus;
        try
        {
            if (typed.Length > 0 && !NexusApiKeyStore.IsValid(typed))
            {
                SetNexusStatus("Settings.Nexus.InvalidKey");
                return;
            }
            NexusKeyStatus status = typed.Length > 0
                ? await nexus.ValidateKeyAsync(typed, lifetime.Token)
                : await nexus.ValidateStoredKeyAsync(lifetime.Token);
            // The page was closed while the answer was on its way: nothing it returned is shown.
            if (disposed) return;
            if (typed.Length > 0)
            {
                bool persisted = await nexus.SaveKeyAsync(typed, lifetime.Token);
                if (disposed) return;
                NexusApiKey = "";
                SetNexusStatus(persisted ? "Settings.Nexus.Saved" : "Settings.Nexus.MemoryOnly");
            }
            else SetNexusStatus("Settings.Nexus.Valid");
            ShowNexusAccount(status);
        }
        catch (NexusApiException ex) { if (IsLive) SetNexusStatus(NexusMessages.KeyFor(ex.Code)); }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or InvalidOperationException)
        {
            if (IsLive) SetNexusStatus("Nexus.Error.Unavailable");
        }
        finally
        {
            PropertyChanged -= WatchStatus;
            // A closed page keeps the busy flag it showed: its last state is not rewritten.
            if (!disposed) NexusBusy = false;
            if (!disposed && clearedDuringCheck) ClearNexusStatus();
        }
    }

    [RelayCommand(CanExecute = nameof(CanRunNexus))]
    private async Task DeleteNexusKeyAsync()
    {
        NexusBusy = true;
        try
        {
            await nexus.DeleteKeyAsync(lifetime.Token);
            if (disposed) return;
            SetNexusStatus("Settings.Nexus.Deleted");
            ClearNexusAccount();
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or InvalidOperationException)
        {
            if (IsLive) SetNexusStatus("Nexus.Error.Unavailable");
        }
        finally { if (!disposed) NexusBusy = false; }
    }

    // API Access page on the site; the user creates or copies the personal key there.
    [RelayCommand]
    private void OpenNexusApiPage()
    {
        try { Process.Start(new ProcessStartInfo("https://www.nexusmods.com/users/myaccount?tab=api+access") { UseShellExecute = true }); }
        catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception) { }
    }

    private static string FormatLimits(NexusRateLimits limits) => string.Format(CultureInfo.CurrentCulture,
        Loc("Settings.Nexus.Limits"),
        limits.HourlyRemaining?.ToString(CultureInfo.CurrentCulture) ?? "—",
        limits.DailyRemaining?.ToString(CultureInfo.CurrentCulture) ?? "—");

    // Aktualizacje (PAK-121): stable/beta is the user's preference; the OS part of the Velopack
    // channel (win-x64/linux-x64) is added by UpdateService.
    public bool IsStableChannel
    {
        get => !UpdateBetaChannel;
        set { if (value) UpdateBetaChannel = false; }
    }

    public bool IsBetaChannel
    {
        get => UpdateBetaChannel;
        set { if (value) UpdateBetaChannel = true; }
    }

    // A radio click always runs this command, even when the chosen channel is already active:
    // unlike an IsChecked write, it records the explicit preference (PAK-129). Moving to the other
    // channel waits for a confirmation, because the next update is a full download (PAK-108).
    [RelayCommand]
    private void SelectChannel(string? channel)
    {
        if (channel is not ("stable" or "beta")) return;
        bool beta = channel == "beta";
        if (beta != (updates.Channel == UpdateChannel.Beta))
        {
            PendingChannel = channel;
            return;
        }
        PendingChannel = null;
        ApplyChannel(beta);
    }

    [ObservableProperty, NotifyPropertyChangedFor(nameof(ChannelSwitchPending))] private string? pendingChannel;
    public bool ChannelSwitchPending => PendingChannel is not null;

    [RelayCommand]
    private void ConfirmChannelSwitch()
    {
        if (PendingChannel is not { } channel) return;
        PendingChannel = null;
        ApplyChannel(channel == "beta");
    }

    [RelayCommand]
    private void CancelChannelSwitch() => PendingChannel = null;

    // Guards the radio: ApplyChannel writes the value back and must not save it a second time.
    private bool applyingChannel;

    // PAK-107: nothing moves in memory before settings.json accepts the choice. A write that failed
    // leaves the service on the saved channel, so the radio returns there and the page says why
    // instead of diverging from the file until the next start.
    private void ApplyChannel(bool beta)
    {
        var wanted = beta ? UpdateChannel.Beta : UpdateChannel.Stable;
        // Already the saved, explicit choice: nothing to write, the short circuit keeps it that way.
        bool saved = updates.Channel == wanted && updates.ChannelExplicit || updates.SetChannel(wanted);
        applyingChannel = true;
        UpdateBetaChannel = updates.Channel == UpdateChannel.Beta;
        applyingChannel = false;
        UpdateStatusText = saved ? "" : Loc("Settings.Updates.Error.ChannelSave");
        UpdateAvailable = false;
        UpdateSizeText = "";
        OnPropertyChanged(nameof(IsStableChannel));
        OnPropertyChanged(nameof(IsBetaChannel));
    }

    // An IsChecked write (a binding, not the radio's command) takes the same path as the command.
    partial void OnUpdateBetaChannelChanged(bool value)
    {
        if (!applyingChannel) ApplyChannel(value);
    }

    public bool HasUpdateStatus => !string.IsNullOrEmpty(UpdateStatusText);
    partial void OnUpdateStatusTextChanged(string value) => OnPropertyChanged(nameof(HasUpdateStatus));

    // PAK-108: rozmiar pobierania widoczny w sekcji i w dialogu; pusty, gdy manifest go nie podaje.
    public bool HasUpdateSize => !string.IsNullOrEmpty(UpdateSizeText);
    partial void OnUpdateSizeTextChanged(string value) => OnPropertyChanged(nameof(HasUpdateSize));

    public bool HasUpdateProgress => UpdateBusy && UpdateProgress > 0;
    partial void OnUpdateProgressChanged(int value) => OnPropertyChanged(nameof(HasUpdateProgress));
    partial void OnUpdateBusyChanged(bool value) => OnPropertyChanged(nameof(HasUpdateProgress));

    internal UpdateService Updates => updates;

    private bool CanRunUpdate => !UpdateBusy;
    private bool CanInstallUpdate => UpdateAvailable && !UpdateBusy;

    [ObservableProperty] private string updateNewVersion = "";

    // PAK-108: the shell owns windows, so a manual check only asks for the dialog; MainWindow opens
    // it modally, the same way the startup check does. Same seam as Onboarding.VisibilityChanged.
    public event Action? UpdateDialogRequested;

    // What the update section and the dialog show after a check found a version: the package size,
    // empty when the manifest carries no Size (never "0 MB").
    private void ShowUpdate(UpdateCheckResult result)
    {
        UpdateCurrentVersion = updates.CurrentVersion;
        UpdateAvailable = true;
        UpdateNewVersion = result.Version ?? "";
        UpdateSizeText = UpdateService.FormatSize(result.Size);
        UpdateStatusText = string.Format(CultureInfo.CurrentCulture, Loc("Settings.Updates.Available"), UpdateNewVersion);
    }

    [RelayCommand(CanExecute = nameof(CanRunUpdate))]
    private async Task CheckForAppUpdatesAsync()
    {
        UpdateBusy = true;
        UpdateSizeText = "";
        UpdateStatusText = Loc("Settings.Updates.Checking");
        try
        {
            UpdateCheckResult result = await updates.CheckAsync(lifetime.Token);
            // A closed page is not relabelled by an answer that arrived after its Dispose.
            if (disposed) return;
            UpdateCurrentVersion = updates.CurrentVersion;
            if (result.Outcome == UpdateOutcome.Available)
            {
                ShowUpdate(result);
                // PAK-108: a manual check shows the same dialog the start-up check does.
                UpdateDialogRequested?.Invoke();
                return;
            }
            UpdateAvailable = false;
            UpdateStatusText = result.Outcome switch
            {
                UpdateOutcome.DevelopmentMode => string.Format(CultureInfo.CurrentCulture,
                    Loc("Settings.Updates.DevMode"), UpdateCurrentVersion),
                UpdateOutcome.UpToDate => string.Format(CultureInfo.CurrentCulture,
                    Loc("Settings.Updates.UpToDate"), UpdateCurrentVersion),
                _ => UpdateErrorText(result.Error)
            };
        }
        finally { if (!disposed) UpdateBusy = false; }
    }

    // PAK-107/108: the one check after the shell opens. Silent unless an update exists (dev run,
    // offline and "up to date" show nothing); it only reports, the download waits for the user.
    // UpdateBusy is held for the whole check: the feed may take minutes, and without it the
    // Settings button stayed enabled, so a second CheckAsync could run against the same source.
    internal async Task<bool> CheckAtStartupAsync(CancellationToken cancellationToken = default)
    {
        if (UpdateBusy) return false;
        UpdateBusy = true;
        try
        {
            UpdateCheckResult result = await updates.CheckAsync(cancellationToken);
            if (disposed || result.Outcome != UpdateOutcome.Available) return false;
            ShowUpdate(result);
            return true;
        }
        finally { if (!disposed) UpdateBusy = false; }
    }

    [RelayCommand(CanExecute = nameof(CanInstallUpdate))]
    private async Task DownloadAndInstallUpdateAsync()
    {
        UpdateBusy = true;
        UpdateProgress = 0;
        UpdateStatusText = Loc("Settings.Updates.Downloading");
        try
        {
            var progress = new Progress<int>(value =>
            {
                if (disposed) return;
                UpdateProgress = value;
                UpdateStatusText = string.Format(CultureInfo.CurrentCulture,
                    Loc("Settings.Updates.DownloadingProgress"), value);
            });
            UpdateDownloadResult result = await updates.DownloadAsync(progress);
            if (disposed) return;
            if (!result.Success)
            {
                UpdateStatusText = UpdateErrorText(result.Error);
                return;
            }
            UpdateAvailable = false;
            UpdateStatusText = Loc("Settings.Updates.Installing");
            UpdateError apply = updates.ApplyAndRestart();
            if (apply != UpdateError.None) UpdateStatusText = UpdateErrorText(apply);
        }
        finally { if (!disposed) UpdateBusy = false; }
    }

    private string UpdateErrorText(UpdateError error) => string.Format(CultureInfo.CurrentCulture,
        Loc(UpdateService.KeyFor(error)), UpdateCurrentVersion);

    // Tool pins live in the same settings.json, so choosing a version writes through the
    // merging Save(): only tools.<tool>.version is touched, every other node survives.
    private readonly Dictionary<string, string?> toolPins = new(StringComparer.Ordinal);

    // Only a version the user picked is written; the pins read at startup are seeded here so a
    // later save writes the full tools section in the shape Core/Tools expects.
    internal bool SetToolPin(string tool, string? version)
    {
        if (toolPins.TryGetValue(tool, out string? known) && string.Equals(known, version, StringComparison.Ordinal)) return true;
        toolPins[tool] = version;
        return Save();
    }

    internal void NoteToolPin(string tool, string? version) => toolPins[tool] = version;

    public bool HasSecretHint => !string.IsNullOrEmpty(SecretHintText);
    partial void OnSecretHintTextChanged(string value) => OnPropertyChanged(nameof(HasSecretHint));

    public bool HasSecretStatus => !string.IsNullOrEmpty(SecretStatusText);
    partial void OnSecretStatusTextChanged(string value) => OnPropertyChanged(nameof(HasSecretStatus));

    private bool CanMigrate => MigrationConsent && !SecretsBusy;
    private bool CanDelete => ConfirmDelete && !SecretsBusy;
    private bool CanManageSecrets => !SecretsBusy;

    // Reads a random key that was never written: reports availability without touching any secret.
    // A manual refresh is a command like any other: only the page's own closing is expected, every
    // other failure propagates to its caller.
    [RelayCommand(CanExecute = nameof(CanManageSecrets))]
    private Task RefreshStatusAsync() => RunProbe(UpdateStatusAsync, lifetime.Token);

    // The probe runs from the constructor, so the page's lifetime ends it: cancelled is the page
    // closing, not a store answer.
    private static async Task RunProbe(Func<Task> probe, CancellationToken lifetime)
    {
        try { await probe(); }
        catch (OperationCanceledException) when (lifetime.IsCancellationRequested) { }
    }

    private async Task UpdateStatusAsync()
    {
        var token = lifetime.Token;
        string state = "available", error = "";
        try
        {
            // A closed page never probes the store: the answer would only be written to state nobody reads.
            if (disposed) return;
            if (await activeStore.GetAsync("probe-" + Guid.NewGuid().ToString("N"), token) is { } probe)
                CryptographicOperations.ZeroMemory(probe);
        }
        catch (SecretStoreException ex) { (state, error) = Describe(ex.Code); }
        catch (CryptographicException ex) { (state, error) = Describe(CodeOf(ex)); }
        // shortcut: legacy entries are detected by the <key>.bin file, not by EncryptedStore.NeedsMigration,
        // which is only known after a load; upgrade when the account services can report their own state.
        bool pending = secretKeys.Any(key => File.Exists(Path.Combine(secretDirectory, key + ".bin")));
        string hint = HintFor(state);
        await Dispatcher.UIThread.InvokeAsync(() =>
        {
            // Checked inside the posted block too: the page may have been closed while this waited.
            if (disposed) return;
            NeedsMigration = pending;
            SecretStateText = LocalizationService.Instance["Settings.Secrets.State." + state];
            SecretHintText = hint;
            if (error.Length > 0) SecretStatusText = error;
        });
    }

    // Maps a SECRET_STORE_* code onto the state label and localized message.
    private static (string State, string Error) Describe(string code) => code switch
    {
        "SECRET_STORE_LOCKED" => ("locked", Loc("Settings.Secrets.Error.Locked")),
        "SECRET_STORE_CONSENT_REQUIRED" => ("unavailable", Loc("Settings.Secrets.Error.ConsentRequired")),
        "SECRET_STORE_TIMEOUT" => ("unavailable", Loc("Settings.Secrets.Error.Timeout")),
        _ => ("unavailable", Loc("Settings.Secrets.Error.Unavailable"))
    };

    private static string CodeOf(CryptographicException ex)
    {
        int colon = ex.Message.IndexOf(':');
        return ex.Message.StartsWith("SECRET_STORE_", StringComparison.Ordinal) && colon > 0 ? ex.Message[..colon] : "SECRET_STORE_UNAVAILABLE";
    }

    private static string Loc(string key) => LocalizationService.Instance[key];

    private static string LocalizedFormat(string key, params object[] args) =>
        string.Format(CultureInfo.CurrentCulture, Loc(key), args);

    // A cleared status stays cleared: the key is dropped and nothing rebuilds it until a new request.
    private void SetNexusStatus(string key)
    {
        nexusTexts = nexusTexts with { StatusKey = key };
        NexusStatusText = Loc(key);
    }

    private void ClearNexusStatus()
    {
        nexusTexts = nexusTexts with { StatusKey = null };
        NexusStatusText = "";
    }

    private void SetNexusOAuthText(string key)
    {
        nexusTexts = nexusTexts with { OAuthKey = key };
        NexusOAuthStatusText = Loc(key);
    }

    private void ClearNexusOAuthText()
    {
        nexusTexts = nexusTexts with { OAuthKey = null };
        NexusOAuthStatusText = "";
    }

    // Called by the view every time the page is shown. The subscription belongs to the view, not to the
// page: a page navigated away from and back to gets a new view, and the stored sentences must follow
// the language again. Subscribing twice is the same as once, and a page disposed in between stays dead.
    public void AttachLanguage()
    {
        if (disposed) return;
        var source = LocalizationService.Instance;
        source.PropertyChanged -= OnLanguageChanged;
        source.PropertyChanged += OnLanguageChanged;
    }

    // The page kept no handler once it is closed: a subscription left behind by a view that was
    // torn down before this page is not reached again.
    public void DetachLanguage() => LocalizationService.Instance.PropertyChanged -= OnLanguageChanged;

    private void OnLanguageChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        // Only the plain switch starts a rename: the indexer notice that follows it would rename twice.
        if (e.PropertyName != nameof(LocalizationService.CurrentLanguage)) return;
        RelocalizeNexus();
    }

    // PAK-147: from the stored answer, not from the shown text: the account, free/premium, the
    // limits, the OAuth notice and the status are formatted again in the new language, offline.
    private void RelocalizeNexus()
    {
        if (disposed) return;
        if (nexusTexts.StatusKey is { } statusKey) NexusStatusText = Loc(statusKey);
        if (nexusTexts.OAuthKey is { } oauthKey) NexusOAuthStatusText = Loc(oauthKey);
        if (nexusUser is { } user && nexusLimits is { } limits) ShowNexusAccount(user, limits);
    }

    private string HintFor(string state) => state switch
    {
        "locked" => Loc("Settings.Secrets.Hint.UnlockWallet"),
        "unavailable" when SecretProvider == "libsecret" => Loc("Settings.Secrets.Hint.NoDaemon"),
        "unavailable" => Loc("Settings.Secrets.Hint.Unavailable"),
        _ => ""
    };

    [RelayCommand(CanExecute = nameof(CanMigrate))]
    private async Task MigrateSecretsAsync()
    {
        // ExecuteAsync ignores CanExecute, so the consent check is enforced here too.
        if (!CanMigrate) return;
        SecretsBusy = true;
        try
        {
            await SecretMigration.SetConsentAsync(secretDirectory, true, lifetime.Token);
            await migrateSecrets(secretKeys, lifetime.Token);
            if (disposed) return;
            SecretStatusText = Loc("Settings.Secrets.Migrated");
        }
        catch (Exception ex)
        {
            if (!IsLive) return;
            SecretStatusText = ex switch
            {
                SecretStoreException store => Describe(store.Code).Error,
                // Migration verification keeps the legacy file untouched; say so explicitly.
                CryptographicException crypto when crypto.Message.Contains("SECRET_STORE_MIGRATION_FAILED", StringComparison.Ordinal)
                    => Loc("Settings.Secrets.Error.MigrationFailed"),
                CryptographicException crypto => Describe(CodeOf(crypto)).Error,
                IOException or UnauthorizedAccessException => Loc("Settings.Secrets.Error.Unavailable"),
                _ => Loc("Settings.Secrets.Error.Unavailable")
            };
        }
        finally { if (!disposed) SecretsBusy = false; }
        await UpdateStatusAsync();
    }

    // Session-only unlock of the consented file store; the password is never persisted.
    [RelayCommand(CanExecute = nameof(CanManageSecrets))]
    private async Task UnlockFallbackAsync()
    {
        if (!FallbackConsent || string.IsNullOrEmpty(FallbackPassword))
        {
            SecretStatusText = Loc("Settings.Secrets.Error.ConsentRequired");
            return;
        }
        string password = FallbackPassword;
        FallbackPassword = "";
        SecretsBusy = true;
        try
        {
            // The session store is switched even for a closed page: this state belongs to the session,
            // not to the page, and a reopened page must see the unlocked store.
            activeStore = new ConsentFileStore(secretDirectory, true, password);
            if (!disposed)
            {
                SecretProvider = ProviderFor(activeStore);
                SecretStatusText = Loc("Settings.Secrets.FallbackUnlocked");
            }
        }
        finally { if (!disposed) SecretsBusy = false; }
        await UpdateStatusAsync();
    }

    [RelayCommand(CanExecute = nameof(CanDelete))]
    private async Task DeleteSecretsAsync()
    {
        if (!CanDelete) return;
        SecretsBusy = true;
        // The token for the whole run: a closed page stops deleting at the next key boundary. A key
        // already being deleted still finishes, so a session store never keeps half of a key.
        var token = lifetime.Token;
        string error = "";
        try
        {
            foreach (string key in secretKeys)
            {
                if (token.IsCancellationRequested) return;
                try { await activeStore.DeleteAsync(key, token); }
                catch (SecretStoreException ex) { error = Describe(ex.Code).Error; }
                catch (CryptographicException ex) { error = Describe(CodeOf(ex)).Error; }
                // A session-only fallback store is not the whole picture: the platform store may still hold the key.
                if (!EncryptedStore.TryDeleteFromStore(SecretStoreFactory.Create(), key))
                    error = error.Length > 0 ? error : Loc("Settings.Secrets.Error.Unavailable");
                try { EncryptedStore.DeleteFiles(Path.Combine(secretDirectory, key + ".bin")); }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { error = Loc("Settings.Secrets.Error.Unavailable"); }
            }
            // The device key was deleted with the rest: forget the identity it produced.
            if (secretKeys.Contains(DeviceKeyStore.SecretKey, StringComparer.Ordinal))
                DeviceIdentityServices.Current?.KeyStore.Invalidate();
            if (disposed) return;
            SecretStatusText = error.Length > 0 ? error : Loc("Settings.Secrets.Deleted");
        }
        finally
        {
            // A closed page keeps the state it was closed with, like every other request on this page.
            if (!disposed)
            {
                SecretsBusy = false;
                ConfirmDelete = false;
                NexusSignedIn = false;
            }
        }
        await UpdateStatusAsync();
    }

    // PAK-147: the switch is applied by the service before any handler runs and is not rolled back
    // when one fails, so the language is persisted as soon as it was applied - and the handler's
    // failure is rethrown afterwards, never swallowed.
    partial void OnSelectedLanguageChanged(string value)
    {
        try { LocalizationService.Instance.CurrentLanguage = value; }
        catch
        {
            SaveIfApplied(value);
            throw;
        }
        Save();
    }

    // A refused or not-offered switch leaves the service on the language it had: it must not be
    // written, only the language that was really applied.
    private void SaveIfApplied(string value)
    {
        if (string.Equals(LocalizationService.Instance.CurrentLanguage, value, StringComparison.Ordinal))
            Save();
    }

    partial void OnNexusClientIdChanged(string value) => nexus.ConfigureClientId(value);

    private void Load()
    {
        try
        {
            if (File.Exists(settingsPath))
            {
                using var doc = System.Text.Json.JsonDocument.Parse(File.ReadAllText(settingsPath));
                if (doc.RootElement.TryGetProperty("language", out var language)
                    && language.GetString() is { } value && Languages.Contains(value))
                {
                    SelectedLanguage = value;
                    LocalizationService.Instance.CurrentLanguage = value;
                }
                if (doc.RootElement.TryGetProperty("creatorMode", out var creator)
                    && creator.ValueKind is System.Text.Json.JsonValueKind.True)
#pragma warning disable MVVMTK0034 // read at startup: the field, so loading does not write settings back
                    creatorMode = true;
#pragma warning restore MVVMTK0034
                if (doc.RootElement.TryGetProperty("nexusClientId", out var clientId)
                    && clientId.GetString() is { Length: > 0 } stored)
                    NexusClientId = stored;
            }
        }
        catch { /* corrupt settings never block startup */ }
    }

    // settings.json is shared (language, catalog endpoint, tool pins from Core/Tools, theme,
    // device nick), so every write merges into the existing document under the common gate
    // instead of replacing it, and a corrupt document is left untouched rather than overwritten.
    private bool Save() => Services.SettingsFile.TryUpdate(settingsPath, node =>
    {
        node["language"] = SelectedLanguage;
        node["catalogEndpoint"] = persistedEndpoint;
        node["nexusClientId"] = NexusClientId.Trim();
        node["creatorMode"] = CreatorMode;
        if (toolPins.Count > 0)
        {
            if (node["tools"] is not System.Text.Json.Nodes.JsonObject toolsNode) node["tools"] = toolsNode = [];
            foreach ((string tool, string? version) in toolPins)
            {
                if (toolsNode[tool] is not System.Text.Json.Nodes.JsonObject toolNode) toolsNode[tool] = toolNode = [];
                toolNode["version"] = version;
            }
        }
    });
}
