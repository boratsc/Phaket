using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Phaket.Core.Omrl;
using Phaket.Services;
using Phaket.ViewModels;

namespace Phaket.Tests;

// The downloads page follows the live catalog and the shared language service. A closed window
// must leave neither of them pointing at it: before, the language handler outlived the window and
// the next language switch rebuilt its Items collection on whatever thread made the change.
public sealed class DownloadsViewModelTests
{
    private sealed class StubApi : IModpackApiClient
    {
        public Task<ModpackSearchPage> SearchAsync(string gameId, string? query, string? cursor = null,
            CancellationToken cancellationToken = default) => Task.FromResult(new ModpackSearchPage([], null));

        public Task<ModpackDefinition?> GetAsync(string slug, CancellationToken cancellationToken = default) =>
            Task.FromResult<ModpackDefinition?>(null);
    }

    private static ModpackCatalogViewModel Catalog(string root) =>
        new(null, root, new StubApi(), autoLoad: false);

    private static ModpackDefinition Pack(string name) => new()
    {
        Id = "pack-" + name, Slug = "pack-" + name, Name = name, GameId = "among-us", Version = "1",
        Items = [new ModpackMod { Name = "Mod A", Version = "1" }]
    };

    [AvaloniaFact]
    public void Language_switch_reaches_the_open_page_and_a_disposed_one_is_detached()
    {
        var root = TestAccounts.TempPath();
        var catalog = Catalog(root);
        var downloads = new DownloadsViewModel(root, null, catalog);
        var language = LocalizationService.Instance.CurrentLanguage;
        try
        {
            LocalizationService.Instance.CurrentLanguage = "pl-PL";
            Dispatcher.UIThread.RunJobs();
            Assert.Equal(LocalizationService.Instance["Downloads.Title"], downloads.Title);
            Assert.Equal("Pobieranie", downloads.Title);

            // The open page follows the language: the old handler must not be muted away.
            LocalizationService.Instance.CurrentLanguage = "en";
            Dispatcher.UIThread.RunJobs();
            Assert.Equal(LocalizationService.Instance["Downloads.Title"], downloads.Title);
            Assert.Equal("Downloads", downloads.Title);

            downloads.Dispose();
            downloads.Items.Clear();
            downloads.Items.Add(new DownloadItemViewModel("kept", "", "Downloads.Ready"));
            LocalizationService.Instance.CurrentLanguage = "pl-PL";
            Dispatcher.UIThread.RunJobs();
            // A disposed page no longer runs its rebuild: the sentinel item survives.
            Assert.Single(downloads.Items);
        }
        finally
        {
            LocalizationService.Instance.CurrentLanguage = language;
            downloads.Dispose();
            catalog.Dispose();
        }
    }

    [AvaloniaFact]
    public void Catalog_updates_from_another_thread_rebuild_on_the_ui_thread()
    {
        var root = TestAccounts.TempPath();
        var catalog = Catalog(root);
        var downloads = new DownloadsViewModel(root, null, catalog);
        try
        {
            // No exception may escape: the rebuild is queued instead of touching the collection off-thread.
            var background = Task.Run(() =>
            {
                catalog.SelectedPack = Pack("Threaded");
                catalog.IsInstallRunning = true;
                return Task.CompletedTask;
            });
            Assert.True(background.Wait(TimeSpan.FromSeconds(10)));
            Dispatcher.UIThread.RunJobs();

            Assert.Contains(downloads.Items, item => item.StatusKey == "Downloads.Installing");
        }
        finally
        {
            downloads.Dispose();
            catalog.Dispose();
        }
    }

    [AvaloniaFact]
    public void A_closed_shell_leaves_no_handler_on_the_shared_services()
    {
        var vm = TestAccounts.ViewModel();
        var settings = vm.Settings;
        var window = new MainWindow(vm) { Width = 1280, Height = 800 };
        window.Show();
        var language = LocalizationService.Instance.CurrentLanguage;
        LocalizationService.Instance.CurrentLanguage = language == "pl-PL" ? "en" : "pl-PL";
        Dispatcher.UIThread.RunJobs();
        var before = settings.Legendary.Versions.ToArray();
        vm.Dispose();
        try
        {
            // The window is already closed by the owner: nothing may reach its still-bound controls.
            window.Close();
            // Nothing throws and nothing is rebuilt: both pages are detached from the language service.
            LocalizationService.Instance.CurrentLanguage = language;
            Dispatcher.UIThread.RunJobs();
            Assert.Empty(vm.Downloads.Items);
            // A disposed Tools section no longer rebuilds its version combo on a language change.
            Assert.Equal(before, settings.Legendary.Versions);
        }
        finally { LocalizationService.Instance.CurrentLanguage = language; }
    }

    // The GC half of the leak: a disposed page must be collectable even though it was subscribed
    // to the process-wide localization singleton.
    [AvaloniaFact]
    public void A_disposed_page_is_collectable_while_the_language_service_lives_on()
    {
        var root = TestAccounts.TempPath();
        var catalog = Catalog(root);
        WeakReference Collect()
        {
            var page = new DownloadsViewModel(root, null, catalog);
            page.Dispose();
            return new WeakReference(page);
        }

        var reference = Collect();
        GC.Collect();
        GC.WaitForPendingFinalizers();
        GC.Collect();
        Assert.False(reference.IsAlive);
        catalog.Dispose();
    }

    // A rebuild already queued for the UI thread must not run once the page is disposed.
    [AvaloniaFact]
    public void A_rebuild_queued_before_dispose_never_runs_after_it()
    {
        var root = TestAccounts.TempPath();
        var catalog = Catalog(root);
        var downloads = new DownloadsViewModel(root, null, catalog);
        try
        {
            downloads.Items.Add(new DownloadItemViewModel("kept", "", "Downloads.Ready"));
            // The queued rebuild starts only after the page is gone: it must leave the items be.
            Dispatcher.UIThread.Post(() =>
            {
                downloads.Dispose();
                catalog.IsInstallRunning = true;
            }, DispatcherPriority.Background);
            Dispatcher.UIThread.RunJobs();

            Assert.Single(downloads.Items);
            Assert.Equal("kept", downloads.Items[0].Name);
        }
        finally
        {
            downloads.Dispose();
            catalog.Dispose();
        }
    }

    // PAK-147: the language switch rebuilds the items in place. The shown panel stays bound to the
    // one collection instance, so the new items are the ones it renders - and a catalog update
    // right after still reaches it, which a replaced collection could never do.
    [AvaloniaFact]
    public void Language_switch_keeps_the_bound_collection_and_the_panel_follows_it()
    {
        var root = TestAccounts.TempPath();
        var catalog = Catalog(root);
        var game = new GameCatalogItem(GameDefinitions.LoadAll().First(item => item.Slug == "among-us"), "", "");
        var downloads = new DownloadsViewModel(root, game, catalog);
        var window = new Window { Width = 1280, Height = 800, Content = new Phaket.Views.DownloadsView { DataContext = downloads } };
        window.Show();
        try
        {
            LocalizationService.Instance.CurrentLanguage = "pl-PL";
            Dispatcher.UIThread.RunJobs();
            catalog.SelectedPack = Pack("First");
            catalog.IsInstallRunning = true;
            Dispatcher.UIThread.RunJobs();
            var panel = window.GetVisualDescendants().OfType<ItemsControl>().Single();
            Assert.Same(downloads.Items, panel.ItemsSource);
            Assert.Single(panel.GetVisualDescendants().OfType<TextBlock>(), text => text.Text == "First");

            // The language changes: the visible item is rebuilt, the panel shows the new one.
            LocalizationService.Instance.CurrentLanguage = "en";
            Dispatcher.UIThread.RunJobs();
            Assert.Same(downloads.Items, panel.ItemsSource);
            Assert.Single(downloads.Items);
            Assert.Contains(panel.GetVisualDescendants().OfType<TextBlock>(), text => text.Text == "First");

            // A catalog update after the switch still lands: the panel was never left on an old list.
            catalog.SelectedPack = Pack("Second");
            Dispatcher.UIThread.RunJobs();
            Assert.Equal("Second", Assert.Single(downloads.Items).Name);
            Assert.Contains(panel.GetVisualDescendants().OfType<TextBlock>(), text => text.Text == "Second");
        }
        finally
        {
            window.Close();
            downloads.Dispose();
            catalog.Dispose();
        }
    }

    // PAK-147: a worker switches the language through the awaited API; every handler runs on the UI
    // thread, and by the time the worker's await returns the page already shows the new language.
    [AvaloniaFact]
    public async Task A_language_switch_from_a_worker_thread_reaches_the_pages_on_the_ui_thread()
    {
        var root = TestAccounts.TempPath();
        var catalog = Catalog(root);
        var downloads = new DownloadsViewModel(root, null, catalog);
        var language = LocalizationService.Instance.CurrentLanguage;
        try
        {
            LocalizationService.Instance.CurrentLanguage = "pl-PL";
            Dispatcher.UIThread.RunJobs();
            // The worker awaits its own switch: the UI thread applies it and runs the handlers.
            var worker = Task.Run(() => LocalizationService.Instance.SwitchAsync("en"));
            for (var attempt = 0; attempt < 400 && !worker.IsCompleted; attempt++)
            {
                Dispatcher.UIThread.RunJobs();
                await Task.Delay(10);
            }
            Assert.True(worker.IsCompleted, "the worker switch never finished");
            await worker;
            Dispatcher.UIThread.RunJobs();

            // The switch was applied on the UI thread, and the page followed it.
            Assert.Equal("en", LocalizationService.Instance.CurrentLanguage);
            Assert.Equal("Downloads", downloads.Title);
            Assert.Equal(LocalizationService.Instance["Downloads.Title"], downloads.Title);
        }
        finally
        {
            LocalizationService.Instance.CurrentLanguage = language;
            Dispatcher.UIThread.RunJobs();
            downloads.Dispose();
            catalog.Dispose();
        }
    }
}