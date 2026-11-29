using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.ComponentModel;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using Phaket.Services;
using Phaket.ViewModels;

namespace Phaket.ViewModels;

public sealed class DownloadItemViewModel : ViewModelBase
{
    public DownloadItemViewModel(string name, string detail, string statusKey, double progress = 0,
        bool showProgress = false, bool isError = false)
    {
        Name = name;
        Detail = detail;
        StatusKey = statusKey;
        Progress = Math.Clamp(progress, 0, 100);
        ShowProgress = showProgress;
        IsError = isError;
    }

    public string Name { get; }
    public string Detail { get; }
    public string StatusKey { get; }
    public double Progress { get; }
    public bool ShowProgress { get; }
    public bool IsError { get; }
    public string StatusText => LocalizationService.Instance[StatusKey];
    public void RefreshLocalized() => OnPropertyChanged(nameof(StatusText));
}

// Owned by the shell for the life of the window; Dispose detaches it from the shared
// localization service and the catalog, so a closed window keeps none of them alive.
// The application is created here, on purpose: the page is built by the shell before the first
// window shows, and a subscribe to the process-wide language service would otherwise pin the page.
internal sealed class PageLanguageSubscription(PropertyChangedEventHandler handler) : IDisposable
{
    private bool disposed;

    public void Subscribe()
    {
        if (disposed) return;
        LocalizationService.Instance.PropertyChanged += handler;
    }

    public void Dispose()
    {
        if (disposed) return;
        disposed = true;
        LocalizationService.Instance.PropertyChanged -= handler;
    }
}

public partial class DownloadsViewModel : ViewModelBase, IDisposable
{
    private readonly ModpackCatalogViewModel catalog;
    private readonly ModpackStore store;
    private readonly PropertyChangedEventHandler catalogChanged;
    private readonly NotifyCollectionChangedEventHandler localPacksChanged;
    private readonly PageLanguageSubscription language;
    // One token for the life of the page: Dispose cancels a queued rebuild (the catalog starts
    // one) and a rebuild still running, so a closed page never touches its Items again.
    private readonly CancellationTokenSource lifetime = new();
    private bool disposed;
    private GameCatalogItem? game;

    // Every subscription is kept so Dispose removes exactly this page's handlers.
    public DownloadsViewModel(string appDataRoot, GameCatalogItem? game, ModpackCatalogViewModel catalog)
    {
        this.game = game;
        this.catalog = catalog;
        store = new ModpackStore(appDataRoot);
        catalog.PropertyChanged += catalogChanged = OnCatalogChanged;
        catalog.LocalPacks.CollectionChanged += localPacksChanged = (_, _) => Refresh();
        language = new PageLanguageSubscription((_, _) =>
        {
            OnPropertyChanged(nameof(Title));
            OnPropertyChanged(nameof(Subtitle));
            OnPropertyChanged(nameof(EmptyTitle));
            OnPropertyChanged(nameof(EmptyMessage));
            // PAK-147: the bound Text was fitted to the old language (headers, automation names
            // included) and no text change alone undoes that, so the items are rebuilt anew in the
            // new language. Items itself is never replaced: the view stays bound to this instance.
            Refresh();
        });
        // Subscribed once the constructor returned: a page whose construction is still running is
        // never reachable from the process-wide service.
        language.Subscribe();
        Refresh();
    }

    public void Dispose()
    {
        if (disposed) return;
        disposed = true;
        lifetime.Cancel();
        language.Dispose();
        catalog.PropertyChanged -= catalogChanged;
        catalog.LocalPacks.CollectionChanged -= localPacksChanged;
    }

    public ObservableCollection<DownloadItemViewModel> Items { get; } = [];
    [ObservableProperty] private bool isCompactLayout;

    public string Title => LocalizationService.Instance["Downloads.Title"];
    public string Subtitle => LocalizationService.Instance["Downloads.Subtitle"];
    public string EmptyTitle => LocalizationService.Instance["Downloads.EmptyTitle"];
    public string EmptyMessage => LocalizationService.Instance["Downloads.EmptyMessage"];
    public bool HasItems => Items.Count > 0;
    public bool IsEmpty => !HasItems;

    public void SetGame(GameCatalogItem? value)
    {
        if (ReferenceEquals(game, value)) return;
        game = value;
        Refresh();
    }

    private void OnCatalogChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(ModpackCatalogViewModel.IsInstallRunning) or nameof(ModpackCatalogViewModel.IsPlanPreparing)
            or nameof(ModpackCatalogViewModel.IsProgressOpen) or nameof(ModpackCatalogViewModel.IsFailureOpen)
            or nameof(ModpackCatalogViewModel.InstallProgress) or nameof(ModpackCatalogViewModel.InstallErrorKey)
            or nameof(ModpackCatalogViewModel.SelectedPack) or nameof(ModpackCatalogViewModel.Game))
            Refresh();
    }

    // The catalog updates from background work and the language change is raised by whichever
    // thread sets it, so the bound collections are only touched on the UI thread. Dispose
    // cancels a queued rebuild, and a rebuild that was still running returns before its first
    // page mutation: the last state a closed page showed stays as it is.
    // Every dispatch lands in the dispatcher's queue behind a Dispose that is already posted, so a
    // Post from any thread is enough to order the check after the cancel. A dispatch that runs
    // while the page still lived applies at once: it is not held back until the queue drains.
    private void Refresh()
    {
        if (disposed) return;
        if (Dispatcher.UIThread.CheckAccess()) Rebuild();
        else Dispatcher.UIThread.Post(() => { if (!disposed) Rebuild(); }, DispatcherPriority.Background);
    }

    private void Rebuild()
    {
        if (disposed) return;
        var items = new List<DownloadItemViewModel>();
        // PAK-147 review: a plan is only "on its way" once it is being read (the progress gate).
        // The plan gate is a decision waiting for the user, not a download: its cancel closes an
        // open question, so the page never steals that idle gate away from the person reading it.
        var preparing = catalog.IsPlanPreparing || catalog.IsProgressOpen;
        var active = catalog.IsInstallRunning || preparing;
        if (active && catalog.SelectedPack is { } activePack)
        {
            items.Add(new DownloadItemViewModel(activePack.Name, catalog.GameName,
                catalog.IsInstallRunning ? "Downloads.Installing" : "Downloads.Preparing",
                catalog.InstallProgress, showProgress: true));
        }
        else if (catalog.IsFailureOpen && catalog.SelectedPack is { } failedPack)
        {
            items.Add(new DownloadItemViewModel(failedPack.Name, catalog.InstallErrorKey is { } key
                    ? LocalizationService.Instance[key] : LocalizationService.Instance["Downloads.InstallFailed"],
                "Downloads.InstallFailed", isError: true));
        }

        if (game is not null)
            foreach (var localPack in store.ForGame(game.Definition.Slug).OrderBy(pack => pack.Name, StringComparer.OrdinalIgnoreCase))
                items.Add(new DownloadItemViewModel(localPack.Name,
                    string.Format(LocalizationService.Instance["Downloads.ModpackDetail"], localPack.Version, game.Title),
                    "Downloads.Ready"));

        Items.Clear();
        foreach (var item in items) Items.Add(item);
        // PAK-147: the new instances changed too - the panel re-reads a styled Text only when the
        // item itself says so, and this rebuild is what carries the language to a visible one.
        foreach (var item in Items) item.RefreshLocalized();
        OnPropertyChanged(nameof(HasItems));
        OnPropertyChanged(nameof(IsEmpty));
    }
}