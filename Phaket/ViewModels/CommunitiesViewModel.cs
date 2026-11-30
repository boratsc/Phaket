using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Net;
using System.Text.Json;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Phaket.Services;

namespace Phaket.ViewModels;

public sealed record CommunityAccessModeOption(string Value, string Label);

public sealed class CommunityItemViewModel : ViewModelBase
{
    public CommunityItemViewModel(CommunitySummary model) => Model = model;

    public CommunitySummary Model { get; private set; }
    public string Slug => Model.Slug;
    public string Name => Model.Name;
    public string Description => Model.Description;
    // PAK-150 (mockup 09): the community's avatar letters ("Oddział Zamknięty" → "OZ").
    public string Initials => string.Concat(Name.Split(' ', StringSplitOptions.RemoveEmptyEntries).Take(2).Select(word => char.ToUpperInvariant(word[0])));
    public string AccessModeText => LocalizationService.Instance[Model.AccessMode switch
    {
        CommunityAccessModes.Public => "Communities.AccessPublic",
        CommunityAccessModes.Password => "Communities.AccessPassword",
        CommunityAccessModes.InviteCode => "Communities.AccessInviteCode",
        CommunityAccessModes.PasswordOrInviteCode => "Communities.AccessPasswordOrInviteCode",
        _ => "Communities.AccessUnknown"
    }];
    public string MemberCountText => string.Format(LocalizationService.Instance["Communities.MemberCount"], Model.MemberCount);
    public bool IsMember => Model.IsMember;
    public bool CanJoin => !IsMember && CommunityAccessModes.IsKnown(Model.AccessMode);
    public bool HasPackage => !string.IsNullOrWhiteSpace(Model.PackageSlug);
    public string PackageName => Package?.Name ?? Model.PackageSlug ?? LocalizationService.Instance["Communities.NoPackage"];
    public bool HasChannels => Channels.Count > 0;
    public bool HasPackageStatus => HasPackage;
    public string ProfileCompatibilityText => LocalizationService.Instance[ProfileStatusKey];
    public ObservableCollection<CommunityChannel> Channels { get; } = [];
    public ModpackDefinition? Package { get; private set; }
    private string ProfileStatusKey => !HasPackage ? "Communities.NoPackage" : packageUnavailable
        ? "Communities.PackageUnavailable" : profileMatches == true ? "Communities.ProfileMatch" : profileMatches == false
            ? "Communities.ProfileMismatch" : "Communities.ProfileChecking";
    private bool packageUnavailable;
    private bool? profileMatches;

    public void SetSummary(CommunitySummary model)
    {
        Model = model;
        RefreshLocalized();
    }

    public void SetChannels(IEnumerable<CommunityChannel> channels)
    {
        Channels.Clear();
        foreach (var channel in channels) Channels.Add(channel);
        OnPropertyChanged(nameof(HasChannels));
    }

    public void SetPackage(ModpackDefinition? package, bool? profileMatch, bool unavailable = false)
    {
        Package = package;
        profileMatches = profileMatch;
        packageUnavailable = unavailable;
        OnPropertyChanged(nameof(PackageName));
        OnPropertyChanged(nameof(ProfileCompatibilityText));
        OnPropertyChanged(nameof(HasPackageStatus));
    }

    public void RefreshLocalized()
    {
        OnPropertyChanged(nameof(AccessModeText));
        OnPropertyChanged(nameof(MemberCountText));
        OnPropertyChanged(nameof(IsMember));
        OnPropertyChanged(nameof(CanJoin));
        OnPropertyChanged(nameof(HasPackage));
        OnPropertyChanged(nameof(PackageName));
        OnPropertyChanged(nameof(ProfileCompatibilityText));
    }
}

public sealed class CommunityMessageViewModel(CommunityMessage message)
{
    public long Id => message.Id;
    public string Author => string.IsNullOrWhiteSpace(message.AuthorNickname)
        ? LocalizationService.Instance["Chat.UnknownAuthor"] : message.AuthorNickname;
    public string KeyShort => string.IsNullOrWhiteSpace(message.AuthorKey)
        ? LocalizationService.Instance["Chat.UnknownKey"]
        : message.AuthorKey.Length <= 12 ? message.AuthorKey : message.AuthorKey[..6] + "…" + message.AuthorKey[^4..];
    public string Content => message.Content;
    public string Timestamp => message.CreatedAt.ToLocalTime().ToString("t");
    // PAK-150 (mockup 10): a round avatar with the author's letter, its colour stable per author key.
    public string Initial => Author.Length > 0 ? char.ToUpperInvariant(Author[0]).ToString() : "?";
    private static readonly Avalonia.Media.IBrush[] Palette =
        new[] { "#F87171", "#4ADE80", "#60A5FA", "#A78BFA", "#FBBF24", "#2DD4BF", "#F472B6" }
            .Select(color => (Avalonia.Media.IBrush)new Avalonia.Media.SolidColorBrush(Avalonia.Media.Color.Parse(color))).ToArray();
    public Avalonia.Media.IBrush AvatarBrush => Palette[(int)((uint)StableHash(message.AuthorKey.Length > 0 ? message.AuthorKey : Author) % (uint)Palette.Length)];
    private static int StableHash(string value) { unchecked { int hash = 17; foreach (var c in value) hash = hash * 31 + c; return hash; } }
}

public partial class CommunitiesViewModel : ViewModelBase, IDisposable
{
    private readonly ICommunitiesApiClient api;
    private readonly IModpackApiClient packages;
    private readonly string appDataRoot;
    private readonly TimeSpan chatPollInterval;
    private readonly PageLanguageSubscription language;
    // PAK-147: create/join/leave are cancelled with the page. Their own catches stay silent once the
    // token is cancelled, so a closed page never shows the failure of a request it no longer owns.
    private readonly CancellationTokenSource lifetime = new();
    private CancellationTokenSource? searchCancellation;
    // PAK-147: the search whose debounce has not ended yet. It holds nothing in the field, so a
    // refresh can never supersede it by cancelling a source it does not own.
    private CancellationTokenSource? pendingSearch;
    private CancellationTokenSource? selectedLoadCancellation;
    private CancellationTokenSource? channelPollingCancellation;
    private Task? refreshTask;
    private long chatCursor;
    private int selectionGeneration;
    // Bumped by Dispose and by every explicit refresh: an answer of an older generation is not
    // shown, and an answer made by test stubs that ignore the token is still refused after a dispose.
    private int refreshGeneration;
    private int refreshes;
    private int consecutivePollFailures;
    private bool hasLoaded;
    private bool disposed;
    // Runs whose request is in flight, and runs stopped while one was: their release is deferred.
    private readonly HashSet<CancellationTokenSource> claims = [];
    private readonly HashSet<CancellationTokenSource> releasedWhileClaimed = [];

    // Review Ś5: a server that keeps failing must not be polled forever.
    internal const int MaxConsecutivePollFailures = 5;

    public CommunitiesViewModel(GameCatalogItem? game, string appDataRoot, ICommunitiesApiClient api,
        IModpackApiClient packages, TimeSpan? chatPollInterval = null)
    {
        Game = game;
        this.appDataRoot = appDataRoot;
        this.api = api;
        this.packages = packages;
        this.chatPollInterval = chatPollInterval ?? TimeSpan.FromSeconds(4);
        IsDemoMode = api.IsDemoMode;
        Communities.CollectionChanged += (_, _) =>
        {
            OnPropertyChanged(nameof(HasCommunities));
            OnPropertyChanged(nameof(IsEmpty));
            OnPropertyChanged(nameof(ShowEmptyState));
        };
        language = new PageLanguageSubscription((_, _) =>
        {
            OnPropertyChanged(nameof(Title));
            OnPropertyChanged(nameof(Subtitle));
            OnPropertyChanged(nameof(ModeNotice));
            OnPropertyChanged(nameof(OfflineNotice));
            OnPropertyChanged(nameof(EmptyTitle));
            OnPropertyChanged(nameof(EmptyMessage));
            OnPropertyChanged(nameof(ChatTitle));
            OnPropertyChanged(nameof(JoinDialogTitle));
            foreach (var community in Communities) community.RefreshLocalized();
            SelectedCommunity?.RefreshLocalized();
            RefreshAccessModes();
        });
        RefreshAccessModes();
        // Subscribed after the constructor: a page whose construction is still running is never
        // reachable from the process-wide service.
        language.Subscribe();
    }

    // Called as the shell navigates away: the source is released on the UI thread once its search
    // is queued behind this dispose, exactly as a close is ordered on the page's own queue.
    public void DetachSearch()
    {
        if (disposed) return;
        // Both owners are taken out before anything is cancelled: a cancelled source the field still
        // points at is a source the next search would cancel again.
        Interlocked.Exchange(ref searchCancellation, null)?.Cancel();
        Interlocked.Exchange(ref pendingSearch, null)?.Cancel();
    }

    public void Dispose()
    {
        if (disposed) return;
        disposed = true;
        refreshGeneration++;
        // Every request this page owns is stopped here; the catch blocks below check the token and
        // write nothing for a cancelled one.
        lifetime.Cancel();
        // Dropped here and released by the search or the refresh that owned it: neither a dispose nor
        // a later search ever cancels (or disposes) a source that is already dead.
        Interlocked.Exchange(ref searchCancellation, null)?.Cancel();
        Interlocked.Exchange(ref pendingSearch, null)?.Cancel();
        Interlocked.Exchange(ref selectedLoadCancellation, null)?.Cancel();
        StopChannelPolling();
        language.Dispose();
    }

    public GameCatalogItem? Game { get; private set; }
    public ObservableCollection<CommunityItemViewModel> Communities { get; } = [];
    public ObservableCollection<CommunityChannel> ChatChannels { get; } = [];
    public ObservableCollection<CommunityMessageViewModel> ChatMessages { get; } = [];
    public ObservableCollection<CommunityAccessModeOption> AccessModes { get; } = [];

    [ObservableProperty] private string searchText = "";
    [ObservableProperty] private bool isLoading;
    [ObservableProperty] private bool isOffline;
    [ObservableProperty] private bool isDemoMode;
    [ObservableProperty] private bool isCompactLayout;
    [ObservableProperty] private bool isCommunityDetailsSelected;
    [ObservableProperty] private bool isBusy;
    [ObservableProperty] private bool isCreateDialogOpen;
    [ObservableProperty] private bool isJoinDialogOpen;
    [ObservableProperty] private bool isJoinCodeDialogOpen;
    [ObservableProperty] private bool isChatOpen;
    [ObservableProperty] private string statusMessage = "";
    [ObservableProperty] private string communityError = "";
    [ObservableProperty] private string joinError = "";
    [ObservableProperty] private string newCommunityName = "";
    [ObservableProperty] private string newCommunityDescription = "";
    [ObservableProperty] private string newAccessMode = CommunityAccessModes.Public;
    [ObservableProperty] private string newPassword = "";
    [ObservableProperty] private string newInviteCode = "";
    [ObservableProperty] private string newPackageSlug = "";
    [ObservableProperty] private CommunityAccessModeOption? selectedAccessMode;
    [ObservableProperty] private CommunityItemViewModel? selectedCommunity;
    [ObservableProperty] private CommunityItemViewModel? joinTarget;
    [ObservableProperty] private string joinPassword = "";
    [ObservableProperty] private string joinInviteCode = "";
    [ObservableProperty] private string joinCommunitySlug = "";
    [ObservableProperty] private CommunityItemViewModel? chatCommunity;
    [ObservableProperty] private CommunityChannel? selectedChatChannel;
    [ObservableProperty] private string chatDraft = "";
    [ObservableProperty] private string chatStatus = "";
    [ObservableProperty] private bool isSendingMessage;

    public string Title => LocalizationService.Instance["Communities.Title"];
    public string Subtitle => LocalizationService.Instance["Communities.Subtitle"];
    public string ModeNotice => IsDemoMode ? LocalizationService.Instance["Communities.DemoMode"] : "";
    public string OfflineNotice => IsOffline ? LocalizationService.Instance["Communities.Offline"] : "";
    public string EmptyTitle => LocalizationService.Instance[SearchText.Length == 0 ? "Communities.EmptyTitle" : "Communities.NoResultsTitle"];
    public string EmptyMessage => LocalizationService.Instance[SearchText.Length == 0 ? "Communities.EmptyMessage" : "Communities.NoResultsMessage"];
    public string ChatTitle => ChatCommunity is null ? LocalizationService.Instance["Chat.Title"] :
        string.Format(LocalizationService.Instance["Chat.TitleForCommunity"], ChatCommunity.Name);
    public string JoinDialogTitle => string.Format(LocalizationService.Instance["Communities.JoinTitle"], JoinTarget?.Name ?? "");
    public string ChatDemoNotice => IsDemoMode ? LocalizationService.Instance["Chat.DemoMode"] : "";
    public bool HasCommunities => Communities.Count > 0;
    public bool IsEmpty => !HasCommunities && !IsLoading;
    public bool ShowEmptyState => IsEmpty && ShowCommunityList;
    public bool ShowCommunityList => !IsCompactLayout || !IsCommunityDetailsSelected;
    public bool ShowCommunityDetails => HasSelectedCommunity && (!IsCompactLayout || IsCommunityDetailsSelected);
    public bool IsNotLoading => !IsLoading;
    public bool IsNotBusy => !IsBusy;
    public bool HasNoChatMessages => !HasChatMessages;
    public bool IsNotChatSending => !IsSendingMessage;
    public double ListPaneWidth => IsCompactLayout ? 320 : 420;
    public double DetailPaneWidth => IsCompactLayout ? 320 : 520;
    public bool HasSelectedCommunity => SelectedCommunity is not null;
    public bool HasStatusMessage => !string.IsNullOrWhiteSpace(StatusMessage);
    public bool HasCommunityError => !string.IsNullOrWhiteSpace(CommunityError);
    public bool HasJoinError => !string.IsNullOrWhiteSpace(JoinError);
    public bool HasChatStatus => !string.IsNullOrWhiteSpace(ChatStatus);
    // Ś5: only a channel that gave up entirely offers the explicit reconnect; a single failed poll retries itself.
    public bool IsChatConnectionLost => ChatStatus == LocalizationService.Instance["Chat.ConnectionLost"];
    public bool IsPasswordAccess => NewAccessMode is CommunityAccessModes.Password or CommunityAccessModes.PasswordOrInviteCode;
    public bool IsInviteCodeAccess => NewAccessMode is CommunityAccessModes.InviteCode or CommunityAccessModes.PasswordOrInviteCode;
    public bool JoinNeedsPassword => JoinTarget?.Model.AccessMode is CommunityAccessModes.Password or CommunityAccessModes.PasswordOrInviteCode;
    public bool JoinNeedsCode => JoinTarget?.Model.AccessMode is CommunityAccessModes.InviteCode or CommunityAccessModes.PasswordOrInviteCode;
    public bool CanSendMessage => IsChatOpen && ChatCommunity?.IsMember == true && SelectedChatChannel is not null &&
        !IsSendingMessage && !string.IsNullOrWhiteSpace(ChatDraft) && ChatDraft.Length <= 2000;
    public bool HasChatMessages => ChatMessages.Count > 0;
    public bool HasChatChannels => ChatChannels.Count > 0;
    public string ChatEmptyMessage => ChatCommunity is null || !ChatCommunity.IsMember
        ? LocalizationService.Instance["Chat.NoJoinedCommunity"] : LocalizationService.Instance["Chat.EmptyMessages"];

    partial void OnSearchTextChanged(string value)
    {
        if (disposed) return;
        OnPropertyChanged(nameof(EmptyTitle));
        OnPropertyChanged(nameof(EmptyMessage));
        // The debounce of the text before this one is dropped, never left in the field: a cancelled
        // source a later search cancels again is the ObjectDisposedException this used to be.
        var previous = Interlocked.Exchange(ref pendingSearch, null);
        previous?.Cancel();
        previous?.Dispose();
        var cancellation = new CancellationTokenSource();
        pendingSearch = cancellation;
        // The running refresh is superseded, not shared: the next answer must be this query's.
        refreshGeneration++;
        _ = SearchAfterTypingAsync(cancellation);
    }

    partial void OnIsLoadingChanged(bool value)
    {
        OnPropertyChanged(nameof(EmptyTitle));
        OnPropertyChanged(nameof(IsEmpty));
        OnPropertyChanged(nameof(ShowEmptyState));
        OnPropertyChanged(nameof(IsNotLoading));
    }
    partial void OnIsBusyChanged(bool value) => OnPropertyChanged(nameof(IsNotBusy));
    partial void OnIsCompactLayoutChanged(bool value)
    {
        OnPropertyChanged(nameof(ListPaneWidth));
        OnPropertyChanged(nameof(DetailPaneWidth));
        OnPropertyChanged(nameof(ShowCommunityList));
        OnPropertyChanged(nameof(ShowCommunityDetails));
        OnPropertyChanged(nameof(ShowEmptyState));
    }
    partial void OnIsCommunityDetailsSelectedChanged(bool value)
    {
        OnPropertyChanged(nameof(ShowCommunityList));
        OnPropertyChanged(nameof(ShowCommunityDetails));
        OnPropertyChanged(nameof(ShowEmptyState));
    }
    partial void OnIsOfflineChanged(bool value) => OnPropertyChanged(nameof(OfflineNotice));
    partial void OnIsDemoModeChanged(bool value)
    {
        OnPropertyChanged(nameof(ModeNotice));
        OnPropertyChanged(nameof(ChatDemoNotice));
    }
    partial void OnIsSendingMessageChanged(bool value)
    {
        OnPropertyChanged(nameof(CanSendMessage));
        OnPropertyChanged(nameof(IsNotChatSending));
    }
    partial void OnSelectedAccessModeChanged(CommunityAccessModeOption? value)
    {
        if (value is not null && NewAccessMode != value.Value) NewAccessMode = value.Value;
    }
    partial void OnChatDraftChanged(string value) => OnPropertyChanged(nameof(CanSendMessage));
    partial void OnChatCommunityChanged(CommunityItemViewModel? value)
    {
        OnPropertyChanged(nameof(ChatTitle));
        OnPropertyChanged(nameof(ChatEmptyMessage));
        OnPropertyChanged(nameof(JoinDialogTitle));
    }
    partial void OnSelectedCommunityChanged(CommunityItemViewModel? value)
    {
        OnPropertyChanged(nameof(HasSelectedCommunity));
        OnPropertyChanged(nameof(ShowCommunityDetails));
        if (value is not null) _ = LoadSelectedDetailsAsync(value);
    }
    partial void OnSelectedChatChannelChanged(CommunityChannel? value)
    {
        OnPropertyChanged(nameof(CanSendMessage));
        if (IsChatOpen && value is not null && ChatCommunity is not null) StartChannelPolling(ChatCommunity, value);
    }
    partial void OnIsChatOpenChanged(bool value)
    {
        if (!value) StopChannelPolling();
        OnPropertyChanged(nameof(CanSendMessage));
    }
    partial void OnNewAccessModeChanged(string value)
    {
        OnPropertyChanged(nameof(IsPasswordAccess));
        OnPropertyChanged(nameof(IsInviteCodeAccess));
    }
    partial void OnJoinTargetChanged(CommunityItemViewModel? value)
    {
        OnPropertyChanged(nameof(JoinNeedsPassword));
        OnPropertyChanged(nameof(JoinNeedsCode));
        OnPropertyChanged(nameof(JoinDialogTitle));
    }
    partial void OnStatusMessageChanged(string value) => OnPropertyChanged(nameof(HasStatusMessage));
    partial void OnCommunityErrorChanged(string value) => OnPropertyChanged(nameof(HasCommunityError));
    partial void OnJoinErrorChanged(string value) => OnPropertyChanged(nameof(HasJoinError));
    partial void OnChatStatusChanged(string value)
    {
        OnPropertyChanged(nameof(HasChatStatus));
        OnPropertyChanged(nameof(IsChatConnectionLost));
    }

    public void SetGame(GameCatalogItem? game)
    {
        if (disposed) return;
        Game = game;
        OnPropertyChanged(nameof(Game));
        if (SelectedCommunity is not null) _ = LoadSelectedDetailsAsync(SelectedCommunity);
    }

    // PAK-147: an explicit refresh wins over a search still typing, and a refresh it replaces
    // never writes again. The query is read in one place, so a queued refresh cannot see a stale one.
    [RelayCommand]
    private async Task RefreshAsync()
    {
        if (disposed) return;
        // Both superseded sources are taken out before they are cancelled, so neither is read again.
        // A refresh no longer owns the field: a later search or dispose cancels it, and its own
        // finally below only disposes it.
        Interlocked.Exchange(ref pendingSearch, null)?.Cancel();
        Interlocked.Exchange(ref searchCancellation, null)?.Cancel();
        refreshGeneration++;
        // Armed before the request: a search that completes first cancels its own late write.
        var cancellation = new CancellationTokenSource();
        searchCancellation = cancellation;
        refreshTask = RefreshCoreAsync(SearchText, cancellation.Token);
        try { await refreshTask; }
        finally
        {
            // The field never points at this source again (a later refresh took it already), so the
            // owner releases it here instead of leaving it dead under a Cancel.
            Interlocked.CompareExchange(ref searchCancellation, null, cancellation);
            cancellation.Dispose();
        }
    }

    // Counts the refreshes in flight: a superseded one ends without clearing the indicator of
    // the one that replaced it, and a closed page never leaves a busy indicator behind.
    private void StartLoading()
    {
        if (Interlocked.Increment(ref refreshes) == 1) IsLoading = true;
    }

    private void StopLoading()
    {
        if (Interlocked.Decrement(ref refreshes) == 0) IsLoading = false;
    }

    private async Task RefreshCoreAsync(string query, CancellationToken cancellationToken)
    {
        int generation = refreshGeneration;
        StartLoading();
        StatusMessage = "";
        try
        {
            var page = await api.ListAsync(query, cancellationToken: cancellationToken);
            // The answer may come from a stub that ignores the token, so the generation is checked too.
            if (generation != refreshGeneration || disposed || cancellationToken.IsCancellationRequested) return;
            var visible = page.Communities.Where(community => community.AccessMode != CommunityAccessModes.InviteCode || community.IsMember)
                .Where(community => Matches(community, query)).ToArray();
            var selectedSlug = SelectedCommunity?.Slug;
            Communities.Clear();
            foreach (var community in visible) Communities.Add(new CommunityItemViewModel(community));
            IsOffline = page.IsOffline;
            hasLoaded = true;
            OnPropertyChanged(nameof(HasCommunities));
            var selected = Communities.FirstOrDefault(community => community.Slug == selectedSlug) ?? Communities.FirstOrDefault();
            SelectedCommunity = selected;
            if (page.IsOffline) StatusMessage = OfflineNotice;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { }
        catch (Exception ex)
        {
            if (generation != refreshGeneration || disposed || cancellationToken.IsCancellationRequested) return;
            IsOffline = true;
            hasLoaded = true;
            StatusMessage = ErrorMessage(ex, "Communities.LoadFailed");
        }
        finally
        {
            // A closed page keeps the busy flag it showed: its last state is not touched again.
            if (!disposed) StopLoading();
            // A superseded or closed refresh leaves the rest of the state to the one that replaced it.
            if (generation == refreshGeneration && !disposed && !cancellationToken.IsCancellationRequested)
            {
                OnPropertyChanged(nameof(EmptyTitle));
                OnPropertyChanged(nameof(EmptyMessage));
                OnPropertyChanged(nameof(HasCommunities));
            }
        }
    }

    // The search owns its query and token; an explicit refresh cancels it through pendingSearch. Its
    // own source is released here, and only here: nothing else ever holds or disposes it.
    private async Task SearchAfterTypingAsync(CancellationTokenSource cancellation)
    {
        try
        {
            var cancellationToken = cancellation.Token;
            await Task.Delay(300, cancellationToken);
            // The debounce is over: the field takes the source again for the request that follows.
            if (Interlocked.CompareExchange(ref pendingSearch, null, cancellation) != cancellation) return;
            Interlocked.Exchange(ref searchCancellation, cancellation);
            int generation = ++refreshGeneration;
            await RefreshCoreAsync(SearchText, cancellationToken);
            if (generation != refreshGeneration) return;
        }
        catch (OperationCanceledException) { }
        finally
        {
            // Whatever path ended it, the field must not point at this released source afterwards.
            Interlocked.CompareExchange(ref pendingSearch, null, cancellation);
            Interlocked.CompareExchange(ref searchCancellation, null, cancellation);
            cancellation.Dispose();
        }
    }

    [RelayCommand]
    private void SelectCommunityList() => IsCommunityDetailsSelected = false;

    [RelayCommand]
    private void SelectCommunityDetails()
    {
        if (SelectedCommunity is not null) IsCommunityDetailsSelected = true;
    }

    [RelayCommand]
    private void OpenCreateDialog()
    {
        NewCommunityName = "";
        NewCommunityDescription = "";
        NewPassword = "";
        NewInviteCode = "";
        NewPackageSlug = "";
        NewAccessMode = CommunityAccessModes.Public;
        RefreshAccessModes();
        CommunityError = "";
        IsCreateDialogOpen = true;
    }

    [RelayCommand]
    private void OpenJoinByCodeDialog()
    {
        JoinCommunitySlug = "";
        JoinInviteCode = "";
        JoinError = "";
        IsJoinCodeDialogOpen = true;
    }

    [RelayCommand]
    private void RequestJoin()
    {
        if (SelectedCommunity is not { CanJoin: true } community) return;
        JoinTarget = community;
        JoinPassword = "";
        JoinInviteCode = "";
        JoinError = "";
        IsJoinDialogOpen = true;
    }

    [RelayCommand]
    private async Task CreateCommunityAsync()
    {
        CommunityError = "";
        if (Communities.Any(community => community.Name.Equals(NewCommunityName.Trim(), StringComparison.OrdinalIgnoreCase)))
        {
            CommunityError = LocalizationService.Instance["Communities.NameExists"];
            return;
        }
        var token = lifetime.Token;
        try
        {
            var request = CommunitiesApiClient.ValidateCreateRequest(new(NewCommunityName, NewCommunityDescription,
                NewAccessMode, NewPassword, NewInviteCode, NewPackageSlug));
            IsBusy = true;
            var created = await api.CreateAsync(request, token);
            // A stub may answer after the page was closed: the closed page shows nothing it returned.
            if (disposed) return;
            var item = Upsert(created);
            SelectedCommunity = item;
            IsCreateDialogOpen = false;
            StatusMessage = LocalizationService.Instance["Communities.CreateSuccess"];
        }
        // A cancelled request has no message to show: the page that asked for it is gone or replaced.
        catch (ArgumentException ex) when (!token.IsCancellationRequested)
        {
            CommunityError = ValidationMessage(ex, "Communities.CreateInvalid");
        }
        catch (Exception ex) when (!token.IsCancellationRequested)
        {
            CommunityError = ErrorMessage(ex, "Communities.CreateFailed");
        }
        finally { if (!disposed) IsBusy = false; }
    }

    [RelayCommand]
    private async Task JoinSelectedAsync()
    {
        if (JoinTarget is null) return;
        JoinError = "";
        var token = lifetime.Token;
        try
        {
            CommunitiesApiClient.ValidateJoinRequest(JoinTarget.Model.AccessMode, JoinPassword, JoinInviteCode);
            IsBusy = true;
            var joined = await api.JoinAsync(JoinTarget.Slug, JoinTarget.Model.AccessMode, JoinPassword, JoinInviteCode, token);
            if (disposed) return;
            var item = Upsert(joined with { IsMember = true });
            SelectedCommunity = item;
            IsJoinDialogOpen = false;
            StatusMessage = LocalizationService.Instance["Communities.JoinSuccess"];
        }
        catch (ArgumentException ex) when (!token.IsCancellationRequested) { JoinError = ValidationMessage(ex, "Communities.JoinCredentialsRequired"); }
        catch (Exception ex) when (!token.IsCancellationRequested) { JoinError = ErrorMessage(ex, "Communities.JoinFailed"); }
        finally { if (!disposed) IsBusy = false; }
    }

    [RelayCommand]
    private async Task JoinByCodeAsync()
    {
        JoinError = "";
        var slug = JoinCommunitySlug.Trim();
        var token = lifetime.Token;
        try
        {
            if (!IsValidCommunitySlug(slug)) throw new ArgumentException("Invalid community slug.");
            CommunitiesApiClient.ValidateJoinRequest(CommunityAccessModes.InviteCode, null, JoinInviteCode);
            IsBusy = true;
            var joined = await api.JoinAsync(slug, CommunityAccessModes.InviteCode, null, JoinInviteCode, token);
            if (disposed) return;
            var item = Upsert(joined with { IsMember = true });
            SelectedCommunity = item;
            IsJoinCodeDialogOpen = false;
            StatusMessage = LocalizationService.Instance["Communities.JoinSuccess"];
        }
        catch (ArgumentException ex) when (!token.IsCancellationRequested) { JoinError = ValidationMessage(ex, "Communities.JoinCodeInvalid"); }
        catch (Exception ex) when (!token.IsCancellationRequested) { JoinError = ErrorMessage(ex, "Communities.JoinFailed"); }
        finally { if (!disposed) IsBusy = false; }
    }

    [RelayCommand]
    private async Task LeaveSelectedAsync()
    {
        if (SelectedCommunity is not { IsMember: true } community) return;
        StatusMessage = "";
        var token = lifetime.Token;
        try
        {
            IsBusy = true;
            await api.LeaveAsync(community.Slug, token);
            if (disposed) return;
            var updated = community.Model with { IsMember = false, MemberCount = Math.Max(0, community.Model.MemberCount - 1) };
            Communities.Remove(community);
            if (updated.AccessMode != CommunityAccessModes.InviteCode) Communities.Add(new CommunityItemViewModel(updated));
            SelectedCommunity = Communities.FirstOrDefault();
            StatusMessage = LocalizationService.Instance["Communities.LeaveSuccess"];
        }
        catch (Exception ex) when (!token.IsCancellationRequested) { StatusMessage = ErrorMessage(ex, "Communities.LeaveFailed"); }
        finally { if (!disposed) IsBusy = false; }
    }

    [RelayCommand]
    private void CloseCommunityDialog()
    {
        IsCreateDialogOpen = IsJoinDialogOpen = IsJoinCodeDialogOpen = false;
        CommunityError = JoinError = "";
    }

    [RelayCommand]
    private async Task OpenChatAsync(string? slug = null)
    {
        if (!hasLoaded) await RefreshAsync();
        if (disposed) return;
        IsChatOpen = true;
        ChatStatus = "";
        SelectedChatChannel = null;
        ChatMessages.Clear();
        ChatChannels.Clear();
        OnPropertyChanged(nameof(HasChatMessages));
        OnPropertyChanged(nameof(HasNoChatMessages));
        OnPropertyChanged(nameof(HasChatChannels));
        var community = slug is null ? null : Communities.FirstOrDefault(item => item.Slug == slug && item.IsMember);
        community ??= SelectedCommunity is { IsMember: true } selected ? selected : Communities.FirstOrDefault(item => item.IsMember);
        ChatCommunity = community;
        if (community is null)
        {
            ChatStatus = LocalizationService.Instance["Chat.NoJoinedCommunity"];
            OnPropertyChanged(nameof(ChatEmptyMessage));
            return;
        }

        try
        {
            var details = await api.GetAsync(community.Slug);
            if (disposed) return;
            if (details is null) { ChatStatus = LocalizationService.Instance["Chat.CommunityUnavailable"]; return; }
            foreach (var channel in details.Channels) ChatChannels.Add(channel);
            SelectedChatChannel = ChatChannels.FirstOrDefault();
            if (ChatChannels.Count == 0) ChatStatus = LocalizationService.Instance["Chat.NoChannels"];
        }
        catch (Exception ex)
        {
            if (disposed) return;
            ChatStatus = ErrorMessage(ex, "Chat.LoadFailed");
        }
        OnPropertyChanged(nameof(HasChatChannels));
        OnPropertyChanged(nameof(ChatEmptyMessage));
    }

    [RelayCommand]
    private void CloseChat()
    {
        StopChannelPolling();
        IsChatOpen = false;
        SelectedChatChannel = null;
        ChatStatus = "";
        ChatDraft = "";
    }

    [RelayCommand]
    private async Task SendMessageAsync()
    {
        if (ChatCommunity is null || SelectedChatChannel is null || !CanSendMessage) return;
        var community = ChatCommunity;
        var channel = SelectedChatChannel;
        var text = ChatDraft;
        // Captured before the send: the run it belongs to is taken by reference, never read from the
        // field later, because a stopped run's source is released right after it was stopped.
        var polling = Volatile.Read(ref channelPollingCancellation);
        ChatStatus = "";
        try
        {
            IsSendingMessage = true;
            var sent = await api.SendMessageAsync(community.Slug, channel.Id, text);
            // A closed chat clears these: the answer must not bring them back.
            if (disposed) return;
            ChatDraft = "";
            // PAK-147: a sent message is shown with or without a reply body: the poll that follows reads it.
            // A run replaced while the send was in flight left a released source: the reply is not collected.
            if (sent is not null) AppendMessages([sent], community.Slug, channel.Id);
            else if (polling is not null) await PollChannelOnceAsync(community.Slug, channel.Id, polling);
        }
        catch (OperationCanceledException) { }
        catch (ArgumentException ex)
        {
            if (disposed) return;
            ChatStatus = ValidationMessage(ex, "Chat.MessageInvalid");
        }
        catch (Exception ex)
        {
            if (disposed) return;
            ChatStatus = ErrorMessage(ex, "Chat.SendFailed");
        }
        finally { if (!disposed) IsSendingMessage = false; }
    }

    private void StartChannelPolling(CommunityItemViewModel community, CommunityChannel channel)
    {
        StopChannelPolling();
        consecutivePollFailures = 0;
        chatCursor = 0;
        ChatMessages.Clear();
        ChatStatus = "";
        var cancellation = new CancellationTokenSource();
        channelPollingCancellation = cancellation;
        // The loop owns its source, so a run may always read its own token: a stopped one only
        // releases it on the UI thread, after the release of this run.
        _ = PollChannelAsync(community.Slug, channel.Id, cancellation);
    }

    // A late failure of a superseded run is not a failure of the run now showing: every write is
    // gated by this run's own source still being the chat's, before it touches state at all.
    private bool StillOwner(CancellationTokenSource source) =>
        !disposed && ReferenceEquals(Volatile.Read(ref channelPollingCancellation), source);

    // PAK-147: the token is claimed before it is read, in the same block that asks whether the run
    // still owns it. A run stopped before this point has already released its source (nothing held
    // it), so a claim made after the check returns false instead of touching a dead source.
    private bool TryStart(CancellationTokenSource source, out CancellationToken token)
    {
        lock (claims)
        {
            token = default;
            if (!StillOwner(source)) return false;
            claims.Add(source);
            token = source.Token;
            return true;
        }
    }

    private async Task PollChannelAsync(string slug, string channelId, CancellationTokenSource source)
    {
        if (!TryStart(source, out _)) return;
        try
        {
            while (!source.IsCancellationRequested && IsChatOpen)
            {
                try
                {
                    await PollChannelOnceAsync(slug, channelId, source, claim: false);
                    if (!StillOwner(source)) return;
                    consecutivePollFailures = 0;
                    await Dispatcher.UIThread.InvokeAsync(() =>
                    {
                        if (StillOwner(source) && IsChatOpen && SelectedChatChannel?.Id == channelId) ChatStatus = "";
                    });
                }
                // PAK-147: every cancellation ends the loop. The token is the chat's own, so it is only
                // cancelled by closing or replacing this chat; before, a cancelled request was counted as
                // a failure and the five failures of a cancelled loop could break a later chat.
                catch (OperationCanceledException) { return; }
                // A released source of a run that is no longer the chat's ends it quietly: only the
                // run before the release behaves exactly as it always did.
                catch (ObjectDisposedException) when (!StillOwner(source)) { return; }
                catch (Exception ex)
                {
                    // A failure of a run that was already replaced counts against nothing: it only ends itself.
                    // Five failures of the run still showing are five requests; before the run was judged by
                    // its own source, a late failure of a replaced run could spend one of them.
                    if (!StillOwner(source)) return;
                    if (++consecutivePollFailures >= MaxConsecutivePollFailures) break;
                    await Dispatcher.UIThread.InvokeAsync(() =>
                    {
                        if (StillOwner(source) && IsChatOpen && SelectedChatChannel?.Id == channelId)
                            ChatStatus = ErrorMessage(ex, "Chat.PollFailed");
                    });
                }

                try
                {
                    if (!StillOwner(source)) return;
                    // Started inside the claim and drained outside it: the delay is not a token read.
                    var delay = Task.Delay(chatPollInterval, source.Token);
                    await delay;
                }
                catch (OperationCanceledException) { return; }
                catch (ObjectDisposedException) when (!StillOwner(source)) { return; }
            }

            // A gave-up loop belongs to the chat that is still open; a disposed page says nothing.
            if (!source.IsCancellationRequested && consecutivePollFailures >= MaxConsecutivePollFailures &&
                StillOwner(source))
                await Dispatcher.UIThread.InvokeAsync(() =>
                {
                    if (StillOwner(source) && IsChatOpen && SelectedChatChannel?.Id == channelId)
                        ChatStatus = LocalizationService.Instance["Chat.ConnectionLost"];
                });
        }
        finally { EndClaim(source); }
    }

    // Ś5: after the loop gave up, the user can reconnect to the same channel without reopening the chat.
    [RelayCommand]
    private void RetryChatPolling()
    {
        if (IsChatOpen && ChatCommunity is { } community && SelectedChatChannel is { } channel)
            StartChannelPolling(community, channel);
    }

    private async Task PollChannelOnceAsync(string slug, string channelId, CancellationTokenSource source, bool claim = true)
    {
        var after = chatCursor;
        // PAK-147: the source is claimed before its token is read. A run stopped while it was waiting
        // here releases its own source at once (nothing held it), so a claim after the stop is refused
        // instead of reaching a dead source. The loop already holds its claim; a send does not.
        if (claim && !TryClaim(source)) return;
        try
        {
            var messages = await api.GetMessagesAsync(slug, channelId, after, 50, source.Token);
            // A stub may answer after the token was cancelled: this run's own source still decides, so
            // an answer of a replaced run lands on nothing.
            if (!StillOwner(source)) return;
            await Dispatcher.UIThread.InvokeAsync(() =>
            {
                if (StillOwner(source)) AppendMessages(messages, slug, channelId);
            });
        }
        finally
        {
            // Only the caller that made the claim releases it: the loop keeps its own until it ends.
            if (claim) EndClaim(source);
        }
    }

    // While a run is in a request its source is never released: the release is deferred to the end
    // of that request (EndClaim), so the token of the request is always the token it started with.
    private bool TryClaim(CancellationTokenSource source)
    {
        lock (claims)
        {
            if (!StillOwner(source) || claims.Contains(source)) return false;
            claims.Add(source);
            return true;
        }
    }

    private void EndClaim(CancellationTokenSource source)
    {
        lock (claims)
        {
            if (!claims.Remove(source) || !releasedWhileClaimed.Remove(source)) return;
        }
        // Released here, on the same thread that ends the request: the token is never read after.
        Dispatcher.UIThread.Post(() => source.Dispose(), DispatcherPriority.Background);
    }

    private void AppendMessages(IEnumerable<CommunityMessage> messages, string slug, string channelId)
    {
        if (!IsChatOpen || ChatCommunity?.Slug != slug || SelectedChatChannel?.Id != channelId) return;
        foreach (var message in messages.OrderBy(message => message.Id))
        {
            if (message.Id <= chatCursor || ChatMessages.Any(existing => existing.Id == message.Id)) continue;
            ChatMessages.Add(new CommunityMessageViewModel(message));
            chatCursor = message.Id;
        }
        OnPropertyChanged(nameof(HasChatMessages));
        OnPropertyChanged(nameof(HasNoChatMessages));
    }

    private void StopChannelPolling()
    {
        var stopped = Interlocked.Exchange(ref channelPollingCancellation, null);
        if (stopped is null) return;
        stopped.Cancel();
        // Released once nothing of that run is in a request any more: immediately when it is idle,
        // or at the end of the request it started (EndClaim). A stopped run never holds a dead source.
        ReleaseWhenIdle(stopped);
    }

    private void ReleaseWhenIdle(CancellationTokenSource source)
    {
        lock (claims)
        {
            if (claims.Contains(source)) { releasedWhileClaimed.Add(source); return; }
        }
        // After this replacement has already stopped every write of the old run, so its own loop
        // never looks at a released source. Queued behind it, exactly like Dispose.
        Dispatcher.UIThread.Post(() => source.Dispose(), DispatcherPriority.Background);
    }

    private async Task LoadSelectedDetailsAsync(CommunityItemViewModel item)
    {
        if (disposed) return;
        var generation = ++selectionGeneration;
        // The source is taken out before it is touched: the load it belonged to reads the token it
        // captured, and only the owner releases it, once that load has returned.
        Interlocked.Exchange(ref selectedLoadCancellation, null)?.Cancel();
        var source = new CancellationTokenSource();
        selectedLoadCancellation = source;
        var cancellationToken = source.Token;
        item.SetChannels([]);
        item.SetPackage(null, null);
        try
        {
            if (item.IsMember)
            {
                var details = await api.GetAsync(item.Slug, cancellationToken);
                if (generation != selectionGeneration || disposed || cancellationToken.IsCancellationRequested) return;
                item.SetChannels(details?.Channels ?? []);
            }
            if (!item.HasPackage) return;
            var package = await packages.GetAsync(item.Model.PackageSlug!, cancellationToken);
            if (generation != selectionGeneration || disposed || cancellationToken.IsCancellationRequested) return;
            if (package is null)
            {
                // PAK-147: the item may have been closed with its page while this answer was on its
                // way; a closed item keeps whatever it showed, exactly like the page's own state.
                if (disposed) return;
                item.SetPackage(null, null, unavailable: true);
                return;
            }
            item.SetPackage(package, HasMatchingProfile(package));
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { }
        catch (ObjectDisposedException) when (generation != selectionGeneration) { }
        catch (Exception ex)
        {
            // PAK-147: a closed page writes nothing, neither onto its items nor its status bar.
            if (generation != selectionGeneration || disposed) return;
            // The item was closed with the page before the failure came back: the details are frozen
            // on whatever it showed, exactly like the page's own state.
            if (item.HasPackage) item.SetPackage(null, null, unavailable: true);
            if (ex is CommunityApiException) StatusMessage = ErrorMessage(ex, "Communities.DetailsFailed");
        }
        finally
        {
            // Every path releases its own source, and only after it stopped reading the token.
            Interlocked.CompareExchange(ref selectedLoadCancellation, null, source);
            source.Dispose();
        }
    }

    private bool? HasMatchingProfile(ModpackDefinition pack)
    {
        var path = Path.Combine(appDataRoot, "profiles.json");
        if (!File.Exists(path)) return false;
        try
        {
            // ProfileStore's constructor seeds missing games and writes; read its JSON without triggering that behavior.
            var data = JsonSerializer.Deserialize<Dictionary<string, GameProfileData>>(File.ReadAllText(path));
            if (data is null || !data.TryGetValue(pack.GameId, out var gameData)) return false;
            var items = pack.Items.Where(item => item.Enabled).ToArray();
            return items.Length > 0 && gameData.Profiles.Any(profile =>
                profile.Name.Equals(pack.Name, StringComparison.OrdinalIgnoreCase) && items.All(item => profile.Mods.Any(mod =>
                    mod.Name.Equals(item.Name, StringComparison.OrdinalIgnoreCase) &&
                    mod.Version.Equals(item.Version, StringComparison.OrdinalIgnoreCase))));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            return null;
        }
    }

    private CommunityItemViewModel Upsert(CommunitySummary summary)
    {
        var existing = Communities.FirstOrDefault(community => community.Slug == summary.Slug);
        if (existing is not null)
        {
            // W2: a join reply can come back as a placeholder (name = slug, no description). It may only
            // change membership, never overwrite the real name, description or package of a known group.
            existing.SetSummary(IsPlaceholder(summary)
                ? existing.Model with
                {
                    IsMember = summary.IsMember,
                    MemberCount = Math.Max(existing.Model.MemberCount, summary.MemberCount)
                }
                : summary);
            return existing;
        }
        var created = new CommunityItemViewModel(summary);
        Communities.Insert(0, created);
        OnPropertyChanged(nameof(HasCommunities));
        return created;
    }

    private static bool IsPlaceholder(CommunitySummary summary) => !summary.IsLocalDemo &&
        string.Equals(summary.Name, summary.Slug, StringComparison.Ordinal) && summary.Description.Length == 0;

    private void RefreshAccessModes()
    {
        var selected = NewAccessMode;
        AccessModes.Clear();
        var loc = LocalizationService.Instance;
        AccessModes.Add(new(CommunityAccessModes.Public, loc["Communities.AccessPublic"]));
        AccessModes.Add(new(CommunityAccessModes.Password, loc["Communities.AccessPassword"]));
        AccessModes.Add(new(CommunityAccessModes.InviteCode, loc["Communities.AccessInviteCode"]));
        AccessModes.Add(new(CommunityAccessModes.PasswordOrInviteCode, loc["Communities.AccessPasswordOrInviteCode"]));
        SelectedAccessMode = AccessModes.FirstOrDefault(option => option.Value == selected) ?? AccessModes[0];
    }

    private static bool Matches(CommunitySummary community, string query) => string.IsNullOrWhiteSpace(query) ||
        community.Name.Contains(query, StringComparison.OrdinalIgnoreCase) || community.Description.Contains(query, StringComparison.OrdinalIgnoreCase);

    private static bool IsValidCommunitySlug(string slug) => slug.Length is > 0 and <= 80 &&
        slug.All(character => char.IsAsciiLetterOrDigit(character) || character == '-');

    private string ErrorMessage(Exception exception, string fallbackKey)
    {
        var key = exception switch
        {
            // N5: every 409 used to read as “already a member”; the server tells which one it actually is.
            CommunityApiException { ErrorCode: "DEVICE_REPLAY" } => "Communities.DeviceReplay",
            CommunityApiException { ErrorCode: "COMMUNITY_SLUG_TAKEN" } => "Communities.SlugTaken",
            CommunityApiException { ErrorCode: "JOIN_DENIED" } => "Communities.JoinDenied",
            CommunityApiException { StatusCode: HttpStatusCode.NotFound } => "Communities.NotFound",
            CommunityApiException { StatusCode: HttpStatusCode.Conflict } => "Communities.AlreadyMember",
            CommunityApiException { StatusCode: HttpStatusCode.TooManyRequests } => "Communities.RateLimited",
            CommunityApiException { StatusCode: HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden } => "Communities.DeviceRequired",
            HttpRequestException or TaskCanceledException or IOException => "Communities.Offline",
            _ => fallbackKey
        };
        return LocalizationService.Instance[key];
    }

    private string ValidationMessage(ArgumentException exception, string fallbackKey)
    {
        var key = exception.Message.Contains("8–128", StringComparison.Ordinal) || exception.Message.Contains("8-128", StringComparison.Ordinal)
            ? "Communities.SecretLength"
            : exception.Message.Contains("password or invite code", StringComparison.OrdinalIgnoreCase)
                ? "Communities.SecretRequired" : fallbackKey;
        return LocalizationService.Instance[key];
    }
}
