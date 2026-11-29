using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Net.Http;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Phaket.Services;

namespace Phaket.ViewModels;

public partial class DiscoverViewModel : ViewModelBase, IDisposable
{
    private readonly IModpackApiClient packagesApi;
    private readonly ICommunitiesApiClient communitiesApi;
    private readonly PropertyChangedEventHandler localizationChanged;
    private CancellationTokenSource? searchCancellation;
    // One token for the life of the page: Dispose cancels the search still typing and any
    // refresh in flight, so a closed page never fills its collections again.
    private readonly CancellationTokenSource lifetime = new();
    // Bumped by Dispose and by every explicit refresh: an answer of an older generation is not
    // shown, and one from a stub that ignores the token is still refused after a dispose.
    private int generation;
    // Counts the refreshes in flight: a superseded one ends without clearing the indicator of the
    // one that replaced it, and a closed page never leaves a busy indicator behind.
    private int refreshes;
    private bool disposed;

    public DiscoverViewModel(GameCatalogItem? game, IModpackApiClient packagesApi, ICommunitiesApiClient communitiesApi)
    {
        Game = game;
        this.packagesApi = packagesApi;
        this.communitiesApi = communitiesApi;
        IsDemoMode = communitiesApi.IsDemoMode;
        LocalizationService.Instance.PropertyChanged += localizationChanged = (_, _) =>
        {
            OnPropertyChanged(nameof(Title));
            OnPropertyChanged(nameof(Subtitle));
            OnPropertyChanged(nameof(OfflineNotice));
            OnPropertyChanged(nameof(DemoNotice));
            OnPropertyChanged(nameof(EmptyTitle));
            OnPropertyChanged(nameof(EmptyMessage));
            OnPropertyChanged(nameof(GameName));
            foreach (var community in Communities) community.RefreshLocalized();
            SelectedCommunity?.RefreshLocalized();
        };
    }

    public void Dispose()
    {
        disposed = true;
        generation++;
        lifetime.Cancel();
        var search = searchCancellation;
        searchCancellation = null;
        search?.Cancel();
        LocalizationService.Instance.PropertyChanged -= localizationChanged;
    }

    public GameCatalogItem? Game { get; private set; }
    public ObservableCollection<ModpackDefinition> Packages { get; } = [];
    public ObservableCollection<CommunityItemViewModel> Communities { get; } = [];

    [ObservableProperty] private string searchText = "";
    [ObservableProperty] private bool showCommunities;
    [ObservableProperty] private bool isLoading;
    [ObservableProperty] private bool isOffline;
    [ObservableProperty] private bool isDemoMode;
    [ObservableProperty] private bool isCompactLayout;
    [ObservableProperty] private string statusMessage = "";
    [ObservableProperty] private ModpackDefinition? selectedPackage;
    [ObservableProperty] private CommunityItemViewModel? selectedCommunity;

    public string Title => LocalizationService.Instance["Discover.Title"];
    public string Subtitle => LocalizationService.Instance["Discover.Subtitle"];
    public string GameName => Game?.Title ?? LocalizationService.Instance["Shell.NoGame"];
    public string OfflineNotice => IsOffline ? LocalizationService.Instance["Discover.Offline"] : "";
    public string DemoNotice => IsDemoMode && ShowCommunities ? LocalizationService.Instance["Communities.DemoMode"] : "";
    public bool IsPackageTab => !ShowCommunities;
    public bool IsCommunityTab => ShowCommunities;
    public bool HasPackages => Packages.Count > 0;
    public bool HasCommunities => Communities.Count > 0;
    public bool HasNoPackages => !HasPackages;
    public bool HasNoCommunities => !HasCommunities;
    public bool HasSelectedPackage => SelectedPackage is not null;
    public bool HasSelectedCommunity => SelectedCommunity is not null;
    public bool HasStatusMessage => !string.IsNullOrWhiteSpace(StatusMessage);
    public bool IsNotLoading => !IsLoading;
    public string EmptyTitle => LocalizationService.Instance[SearchText.Length == 0 ? "Discover.EmptyTitle" : "Discover.NoResultsTitle"];
    public string EmptyMessage => LocalizationService.Instance[SearchText.Length == 0 ? "Discover.EmptyMessage" : "Discover.NoResultsMessage"];

    partial void OnSearchTextChanged(string value)
    {
        if (disposed) return;
        OnPropertyChanged(nameof(EmptyTitle));
        OnPropertyChanged(nameof(EmptyMessage));
        QueueSearch();
    }
    partial void OnShowCommunitiesChanged(bool value)
    {
        OnPropertyChanged(nameof(IsPackageTab));
        OnPropertyChanged(nameof(IsCommunityTab));
        OnPropertyChanged(nameof(DemoNotice));
        _ = RefreshAsync();
    }
    partial void OnIsOfflineChanged(bool value) => OnPropertyChanged(nameof(OfflineNotice));
    partial void OnIsDemoModeChanged(bool value) => OnPropertyChanged(nameof(DemoNotice));
    partial void OnIsLoadingChanged(bool value)
    {
        OnPropertyChanged(nameof(EmptyTitle));
        OnPropertyChanged(nameof(EmptyMessage));
        OnPropertyChanged(nameof(IsNotLoading));
    }
    partial void OnStatusMessageChanged(string value) => OnPropertyChanged(nameof(HasStatusMessage));
    partial void OnSelectedPackageChanged(ModpackDefinition? value) => OnPropertyChanged(nameof(HasSelectedPackage));
    partial void OnSelectedCommunityChanged(CommunityItemViewModel? value) => OnPropertyChanged(nameof(HasSelectedCommunity));

    public void SetGame(GameCatalogItem? game)
    {
        if (ReferenceEquals(Game, game)) return;
        Game = game;
        OnPropertyChanged(nameof(Game));
        OnPropertyChanged(nameof(GameName));
        if (!ShowCommunities) _ = RefreshAsync();
    }

    [RelayCommand]
    private void ShowPackagesTab() => ShowCommunities = false;

    [RelayCommand]
    private void ShowCommunitiesTab() => ShowCommunities = true;

    // A source per refresh: the search and the explicit refresh each get their own, so a later
    // Cancel can only reach an operation that is still running (this codebase cancels and disposes
    // a shared source from the UI thread and its operation from the pool).
    // The refresh owns its own source: it supersedes a search that already started (PAK-147).
    [RelayCommand]
    private async Task RefreshAsync()
    {
        if (disposed) return;
        var cancellation = new CancellationTokenSource();
        var previous = Interlocked.Exchange(ref searchCancellation, cancellation);
        previous?.Cancel();
        await RefreshCoreAsync(SearchText, cancellation.Token);
        Dispatcher.UIThread.Post(() =>
        {
            if (!ReferenceEquals(searchCancellation, cancellation)) return;
            searchCancellation = null;
            cancellation.Dispose();
        });
    }

    private async Task RefreshCoreAsync(string query, CancellationToken cancellationToken)
    {
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, lifetime.Token);
        var token = linked.Token;
        int current = ++generation;
        if (Interlocked.Increment(ref refreshes) == 1) IsLoading = true;
        IsOffline = false;
        StatusMessage = "";
        try
        {
            if (ShowCommunities)
            {
                var page = await communitiesApi.ListAsync(query, cancellationToken: token);
                // Checked before the first mutation: a closed page or a newer refresh wins.
                if (stale()) return;
                Communities.Clear();
                foreach (var item in page.Communities.Where(item => item.AccessMode != CommunityAccessModes.InviteCode || item.IsMember))
                    Communities.Add(new CommunityItemViewModel(item));
                IsOffline = page.IsOffline;
                SelectedCommunity = Communities.FirstOrDefault();
                SelectedPackage = null;
            }
            else if (Game?.Definition.Slug is not { } slug)
            {
                Packages.Clear();
                SelectedPackage = null;
                StatusMessage = LocalizationService.Instance["Discover.SelectGame"];
            }
            else
            {
                var page = await packagesApi.SearchAsync(slug, query, cancellationToken: token);
                // The tab may have changed while the answer was on its way: this answer is not its state.
                if (stale() || ShowCommunities) return;
                Packages.Clear();
                foreach (var item in page.Packages) Packages.Add(item);
                IsOffline = page.IsOffline;
                SelectedPackage = Packages.FirstOrDefault();
                SelectedCommunity = null;
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception ex) when (ex is HttpRequestException or IOException or TaskCanceledException or System.Text.Json.JsonException)
        {
            // A failure is checked exactly like an answer: it must not clear a closed or newer page.
            if (stale()) return;
            IsOffline = true;
            StatusMessage = LocalizationService.Instance["Discover.Offline"];
            if (ShowCommunities) { Communities.Clear(); SelectedCommunity = null; }
            else { Packages.Clear(); SelectedPackage = null; }
        }
        finally
        {
            // A closed page keeps the busy flag it showed: its last state is not touched again.
            if (!disposed && Interlocked.Decrement(ref refreshes) == 0) IsLoading = false;
            if (!stale())
            {
                OnPropertyChanged(nameof(HasPackages));
                OnPropertyChanged(nameof(HasCommunities));
                OnPropertyChanged(nameof(HasNoPackages));
                OnPropertyChanged(nameof(HasNoCommunities));
                OnPropertyChanged(nameof(EmptyTitle));
                OnPropertyChanged(nameof(EmptyMessage));
            }
        }

        bool stale() => disposed || current != generation || token.IsCancellationRequested;
    }

    private void QueueSearch()
    {
        var cancellation = new CancellationTokenSource();
        Interlocked.Exchange(ref searchCancellation, cancellation)?.Cancel();
        _ = SearchAfterTypingAsync(cancellation.Token);
    }

    private async Task SearchAfterTypingAsync(CancellationToken cancellationToken)
    {
        try
        {
            await Task.Delay(300, cancellationToken);
            await RefreshCoreAsync(SearchText, cancellationToken);
        }
        catch (OperationCanceledException) { }
    }
}