using System.Globalization;
using System.Net.Http;
using Avalonia.Automation;
using Avalonia.Automation.Peers;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Phaket.Services;
using Phaket.ViewModels;
using Phaket.Views;
using Avalonia.Media.Imaging;

namespace Phaket.Tests;

// Review F2b: the shell keeps one catalog view model per window (install queue, downloads page,
// update badge), stops the chat when leaving communities, and publishes through the signed
// clients instead of leaving them unwired.
public sealed class LifecycleTests
{
    private sealed class StubApi : IModpackApiClient
    {
        public List<ModpackDefinition> Packs { get; init; } = [];

        public Task<ModpackSearchPage> SearchAsync(string gameId, string? query, string? cursor = null,
            CancellationToken cancellationToken = default) => Task.FromResult(new ModpackSearchPage(Packs, null));

        public Task<ModpackDefinition?> GetAsync(string slug, CancellationToken cancellationToken = default) =>
            Task.FromResult(Packs.FirstOrDefault(p => p.Slug == slug));
    }

    // The service work a test holds open between the click and its answer: the test releases it.
    private sealed class Gate
    {
        private readonly TaskCompletionSource completion = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public Task Task => completion.Task;
        public void Release() => completion.TrySetResult();
    }

    // The service work a test holds open: the run's own token answers a stop while its call is
    // still open, so "the service observed the cancellation" is a fact of this run, not timing.
    // An ignoring service returns a successful result after a stop: that is a late answer.
    private sealed class GatedInstaller : IModpackInstallService
    {
        private readonly Gate gate;
        private readonly bool ignored;

        public GatedInstaller(Task gate) : this(gate, ignored: false) { }
        public GatedInstaller(Task gate, bool ignored)
        {
            this.gate = new Gate();
            if (gate.IsCompleted) this.gate.Release();
            else _ = gate.ContinueWith(_ => this.gate.Release(), TaskScheduler.Default);
            this.ignored = ignored;
        }
        private GatedInstaller(Gate gate, bool ignored) { this.gate = gate; this.ignored = ignored; }

        public static (GatedInstaller Installer, Gate Gate) Held(bool ignored = false)
        {
            var gate = new Gate();
            return (new GatedInstaller(gate, ignored), gate);
        }

        public int PrepareCount { get; private set; }
        public int InstallCount { get; private set; }
        // The run's own token: a stop means this one is cancelled while the call is still open.
        public CancellationToken RunToken { get; private set; }

        public Task<ModpackInstallPlan> PrepareAsync(GameCatalogItem game, ModpackDefinition pack,
            CancellationToken cancellationToken = default)
        {
            PrepareCount++;
            return Task.FromResult(new ModpackInstallPlan("test", ["plan"], [], ReadyForExecution: true));
        }

        public async Task<ModpackInstallResult> InstallAsync(GameCatalogItem game, ModpackDefinition pack,
            ModpackInstallPlan plan, IProgress<double>? progress = null, CancellationToken cancellationToken = default)
        {
            InstallCount++;
            RunToken = cancellationToken;
            if (ignored) await gate.Task;
            else await gate.Task.WaitAsync(cancellationToken);
            return new ModpackInstallResult(true, "created-profile", null);
        }
    }

    private sealed class StubPublisher : IModpackPublisher
    {
        public List<(string Slug, bool CreateNew)> Requests { get; } = [];
        public Exception? Failure { get; init; }

        public Task<ModpackPublishResult> PublishAsync(ModpackDefinition package, string slug, bool createNew = true,
            CancellationToken cancellationToken = default)
        {
            Requests.Add((slug, createNew));
            return Failure is null
                ? Task.FromResult(new ModpackPublishResult(slug, 3))
                : Task.FromException<ModpackPublishResult>(Failure);
        }

        public List<string> Withdrawn { get; } = [];
        public Exception? WithdrawFailure { get; set; }
        public Task WithdrawAsync(string slug, CancellationToken cancellationToken = default)
        {
            Withdrawn.Add(slug);
            return WithdrawFailure is null ? Task.CompletedTask : Task.FromException(WithdrawFailure);
        }
    }

    private sealed class RegistrationHandler(string fingerprint, List<string> paths) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            paths.Add(request.RequestUri!.AbsolutePath);
            return Task.FromResult(new HttpResponseMessage(System.Net.HttpStatusCode.OK)
            {
                Content = new StringContent($$"""{"deviceId":"device","fingerprint":"{{fingerprint}}","nick":"Phaket device"}""")
            });
        }
    }

    private static GameCatalogItem Game() => new(GameDefinitions.LoadAll().First(g => g.Slug == "among-us"), "", "");

    private static ModpackDefinition Pack(string name, params ModpackMod[] mods) => new()
    {
        Id = name, Name = name, Author = "Local author", GameId = "among-us", Version = "1.0.0", Items = [.. mods]
    };

    [AvaloniaFact]
    public void Second_visit_of_the_catalog_reuses_the_view_model_the_downloads_page_watches()
    {
        var vm = TestAccounts.ViewModel();
        try
        {
            var first = vm.ModpackCatalog;
            Assert.NotNull(first);

            vm.NavigateCommand.Execute("library");
            vm.NavigateCommand.Execute("catalog");
            vm.NavigateCommand.Execute("game");

            Assert.Same(first, vm.ModpackCatalog);
            Assert.Same(first, vm.CurrentPage);

            // The downloads page follows the live instance, not the one it was handed at startup.
            first!.SelectedPack = Pack("Running pack", new ModpackMod { Name = "Mod A", Version = "1" });
            first.IsInstallRunning = true;
            Assert.Contains(vm.Downloads.Items, item => item.StatusKey == "Downloads.Installing");
            first.IsInstallRunning = false;
            Assert.DoesNotContain(vm.Downloads.Items, item => item.StatusKey == "Downloads.Installing");
        }
        finally { vm.Dispose(); }
    }

    // Two presses never open two passes; the run that ends on the pool still releases the page.
    [AvaloniaFact(Timeout = 60_000)]
    public async Task Running_installation_blocks_a_second_parallel_run()
    {
        string root = TestAccounts.TempPath();
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var installer = new GatedInstaller(gate.Task);
        var vm = new ModpackCatalogViewModel(Game(), root, new StubApi(), installer, autoLoad: false);
        try
        {
            vm.SelectedPack = Pack("Pack", new ModpackMod { Name = "Mod A", Version = "1", Source = "thunderstore" });
            await vm.StartInstallCommand.ExecuteAsync(null);
            Assert.True(vm.IsPlanOpen);

            var running = vm.ConfirmInstallCommand.ExecuteAsync(null);
            // The run opens once the page gets to the service; until then the button is already off.
            await WaitUntilAsync(() => vm.IsInstallRunning);

            // Re-entering the tab or clicking again must not open a second download/apply pass.
            await vm.StartInstallCommand.ExecuteAsync(null);
            await vm.ConfirmInstallCommand.ExecuteAsync(null);
            Assert.Equal(1, installer.InstallCount);
            Assert.Equal(1, installer.PrepareCount);

            gate.SetResult();
            await running;
            // The run ended on the pool: its success is already recorded, the page notices on the loop.
            Settle();
            Assert.False(vm.IsInstallRunning);
            Assert.Equal("Catalog.InstallSuccess", vm.StatusKey);
            Assert.True(vm.IsDoneOpen); // PAK-150 (mockup 05): the own finished run says so in its window
            vm.CloseDoneCommand.Execute(null);
            Assert.False(vm.IsDoneOpen);

            await vm.StartInstallCommand.ExecuteAsync(null);
            Assert.Equal(2, installer.PrepareCount);
        }
        finally
        {
            vm.Dispose();
            if (Directory.Exists(root)) Directory.Delete(root, true);
        }
    }

    // The page helper: start the plan and confirm it, then wait until the run is open (its request
    // reaches InstallAsync) so the test drives the run the page actually holds.
    private static async Task<(Task Run, CancellationToken Token)> StartHeldRunAsync(ModpackCatalogViewModel vm,
        GatedInstaller installer)
    {
        await vm.StartInstallCommand.ExecuteAsync(null);
        Assert.True(vm.IsPlanOpen);
        var run = vm.ConfirmInstallCommand.ExecuteAsync(null);
        await WaitUntilAsync(() => vm.IsInstallRunning && installer.RunToken.CanBeCanceled);
        Assert.True(vm.IsProgressOpen);
        return (run, installer.RunToken);
    }

    // A run that ended on the pool only queues its page changes for the UI loop: reading the page
    // means pumping the loop first, on the thread that owns it (an [AvaloniaFact] test).
    private static void Settle()
    {
        if (Dispatcher.UIThread.CheckAccess()) Dispatcher.UIThread.RunJobs();
    }

    // The run's own continuations may sit on the pool and wait for the UI loop this test holds:
    // the loop is pumped between checks, on a thread that may pump it ([AvaloniaFact] owns it).
    private static async Task WaitUntilAsync(Func<bool> condition)
    {
        for (var waited = 0; waited < 500 && !condition(); waited++)
        {
            await Task.Delay(10);
            if (Dispatcher.UIThread.CheckAccess()) Dispatcher.UIThread.RunJobs();
        }
        Assert.True(condition(), "the page did not reach the run");
    }

    // Closing the panel of a run that is still working stops that very run: the service sees its
    // own token cancelled, the page offers the stop's reason (not a retry of what was stopped),
    // and the run clears everything it holds when it ends.
    [AvaloniaFact]
    public async Task Closing_the_failure_panel_stops_the_running_install_and_reports_the_stop()
    {
        var language = LocalizationService.Instance.CurrentLanguage;
        string root = TestAccounts.TempPath();
        var (installer, gate) = GatedInstaller.Held();
        var vm = new ModpackCatalogViewModel(Game(), root, new StubApi(), installer, autoLoad: false);
        try
        {
            LocalizationService.Instance.CurrentLanguage = "pl-PL";
            vm.SelectedPack = Pack("Pack", new ModpackMod { Name = "Mod A", Version = "1", Source = "thunderstore" });
            var (run, token) = await StartHeldRunAsync(vm, installer);

            vm.CloseFailureCommand.Execute(null);

            // The run's own token is what the service waits on: it is cancelled while the call is open.
            Assert.True(token.IsCancellationRequested);
            await run;

            Assert.False(vm.IsInstallRunning);
            Assert.False(vm.IsProgressOpen);
            Assert.True(vm.IsFailureOpen);
            Assert.Equal("Catalog.InstallCancelled", vm.InstallErrorKey);
            Assert.Equal(LocalizationService.Instance["Catalog.InstallCancelled"], vm.InstallErrorText);
            Assert.True(vm.IsFailureFinal);
            Assert.Equal(LocalizationService.Instance["Catalog.Close"], vm.RetryLabel);
            // Nothing was installed: no profile, no success status, no reason left behind.
            Assert.DoesNotContain(new ProfileStore(root).For("among-us").Profiles, profile => profile.Name == "Pack");
            Assert.Null(vm.StatusKey);
        }
        finally
        {
            LocalizationService.Instance.CurrentLanguage = language;
            vm.Dispose();
            if (Directory.Exists(root)) Directory.Delete(root, true);
        }
    }

    // A service that ignores the token answers after the gate was closed. That late success must
    // not install, register, save a pack or claim success over the stop the user was told about.
    [AvaloniaFact]
    public async Task A_late_answer_after_the_stop_does_not_install_or_replace_the_reason()
    {
        var language = LocalizationService.Instance.CurrentLanguage;
        string root = TestAccounts.TempPath();
        var (installer, gate) = GatedInstaller.Held(ignored: true);
        var vm = new ModpackCatalogViewModel(Game(), root, new StubApi(), installer, autoLoad: false);
        try
        {
            LocalizationService.Instance.CurrentLanguage = "pl-PL";
            var pack = Pack("Late pack", new ModpackMod { Name = "Mod A", Version = "1", Source = "thunderstore" });
            vm.SelectedPack = pack;

            var (run, token) = await StartHeldRunAsync(vm, installer);
            vm.CloseFailureCommand.Execute(null);
            Assert.True(token.IsCancellationRequested);
            // The answer arrives after the stop: the service ignores the token, as a tool that is
            // mid-work can. The page must still hold the stop, not the success it answered with.
            gate.Release();
            await run;
            Assert.False(vm.IsInstallRunning);
            Settle();

            Assert.True(vm.IsFailureOpen, vm.InstallErrorKey);
            Assert.Equal("Catalog.InstallCancelled", vm.InstallErrorKey);
            Assert.True(vm.IsFailureFinal);
            Assert.Null(vm.StatusKey);
            Assert.DoesNotContain(new ProfileStore(root).For("among-us").Profiles, profile => profile.Name == "Late pack");
            Assert.DoesNotContain(new ModpackStore(root).ForGame("among-us"), saved => saved.Name == "Late pack");
        }
        finally
        {
            LocalizationService.Instance.CurrentLanguage = language;
            vm.Dispose();
            if (Directory.Exists(root)) Directory.Delete(root, true);
        }
    }

    // One run at a time is only the truth when a finished run releases the page, whether it
    // succeeded, failed, or was stopped: the next run must neither be refused nor arrive cancelled.
    [AvaloniaFact]
    public async Task A_finished_run_releases_the_page_however_it_ended()
    {
        var language = LocalizationService.Instance.CurrentLanguage;
        string root = TestAccounts.TempPath();
        var installer = new ScriptedInstaller();
        var vm = new ModpackCatalogViewModel(Game(), root, new StubApi(), installer, autoLoad: false);
        try
        {
            LocalizationService.Instance.CurrentLanguage = "pl-PL";
            vm.SelectedPack = Pack("Scripted pack", new ModpackMod { Name = "Mod A", Version = "1", Source = "thunderstore" });

            // Success.
            await vm.StartInstallCommand.ExecuteAsync(null);
            Assert.True(vm.IsPlanOpen);
            await vm.ConfirmInstallCommand.ExecuteAsync(null);
            Assert.False(vm.IsInstallRunning);
            Assert.Equal("Catalog.InstallSuccess", vm.StatusKey);

            // Every next run carries a token of its own, never the finished run's.
            CancellationToken lastRun = default;
            async Task RunWith(Func<CancellationToken, Task<ModpackInstallResult>> next)
            {
                installer.Next = next;
                await vm.StartInstallCommand.ExecuteAsync(null);
                Assert.True(vm.IsPlanOpen);
                await vm.ConfirmInstallCommand.ExecuteAsync(null);
                Assert.False(vm.IsInstallRunning);
                Settle();
                lastRun = installer.LastToken;
            }

            // A failure result offers a retry and releases the page the same way.
            await RunWith(_ => Task.FromResult(new ModpackInstallResult(false, "", "Catalog.InstallArchiveUnsupported")));
            Assert.True(vm.IsFailureOpen);
            Assert.Equal("Catalog.InstallArchiveUnsupported", vm.InstallErrorKey);
            Assert.False(vm.IsFailureFinal);
            Assert.Equal(LocalizationService.Instance["Catalog.Retry"], vm.RetryLabel);
            vm.CloseFailureCommand.Execute(null);

            // An exception is reported as a failure, not left as a stuck run.
            await RunWith(_ => Task.FromException<ModpackInstallResult>(new IOException("disk")));
            Assert.True(vm.IsFailureOpen);
            Assert.Equal("Catalog.InstallFailed", vm.InstallErrorKey);
            vm.CloseFailureCommand.Execute(null);

            // A stop mid-run arrives as a stop, and the page is free again afterwards.
            var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            installer.Next = async token =>
            {
                await gate.Task.WaitAsync(token);
                return new ModpackInstallResult(true, "created-profile", null);
            };
            await vm.StartInstallCommand.ExecuteAsync(null);
            var stopped = vm.ConfirmInstallCommand.ExecuteAsync(null);
            await WaitUntilAsync(() => vm.IsInstallRunning);
            vm.CloseFailureCommand.Execute(null);
            gate.SetResult();
            await stopped;
            await WaitUntilAsync(() => !vm.IsInstallRunning);
            Settle();
            Assert.Equal("Catalog.InstallCancelled", vm.InstallErrorKey);
            Assert.True(vm.IsFailureFinal);
            vm.CloseFailureCommand.Execute(null);

            await RunWith(_ => Task.FromResult(new ModpackInstallResult(true, "created-profile", null)));
            Assert.True(installer.InstallCount == 5, $"every run after a finished one must start, was {installer.InstallCount}");
            Assert.True(lastRun.CanBeCanceled);
            Assert.False(lastRun.IsCancellationRequested);
            Assert.Equal("Catalog.InstallSuccess", vm.StatusKey);
        }
        finally
        {
            LocalizationService.Instance.CurrentLanguage = language;
            vm.Dispose();
            if (Directory.Exists(root)) Directory.Delete(root, true);
        }
    }

    // An installer whose every call is chosen by the test.
    private sealed class ScriptedInstaller : IModpackInstallService
    {
        public Func<CancellationToken, Task<ModpackInstallResult>> Next { get; set; } =
            _ => Task.FromResult(new ModpackInstallResult(true, "created-profile", null));
        public int InstallCount { get; private set; }
        public CancellationToken LastToken { get; private set; }

        public Task<ModpackInstallPlan> PrepareAsync(GameCatalogItem game, ModpackDefinition pack,
            CancellationToken cancellationToken = default) =>
            Task.FromResult(new ModpackInstallPlan("test", ["plan"], [], ReadyForExecution: true));

        public Task<ModpackInstallResult> InstallAsync(GameCatalogItem game, ModpackDefinition pack,
            ModpackInstallPlan plan, IProgress<double>? progress = null, CancellationToken cancellationToken = default)
        {
            InstallCount++;
            LastToken = cancellationToken;
            return Next(cancellationToken);
        }
    }

    [AvaloniaFact]
    public void Disposed_catalog_stops_being_kept_alive_by_the_localization_service()
    {
        string root = TestAccounts.TempPath();
        try
        {
            WeakReference reference = CreateAndDispose(root);
            GC.Collect();
            GC.WaitForPendingFinalizers();
            GC.Collect();
            Assert.False(reference.IsAlive);
        }
        finally { if (Directory.Exists(root)) Directory.Delete(root, true); }

        static WeakReference CreateAndDispose(string appDataRoot)
        {
            var vm = new ModpackCatalogViewModel(Game(), appDataRoot, new StubApi(),
                new GatedInstaller(Task.CompletedTask), autoLoad: false);
            vm.Dispose();
            return new WeakReference(vm);
        }
    }

    [AvaloniaFact]
    public void Leaving_communities_closes_the_chat_and_its_polling()
    {
        var vm = TestAccounts.ViewModel();
        try
        {
            vm.CurrentPage = vm.Communities;
            vm.Communities.IsChatOpen = true;

            vm.NavigateCommand.Execute("catalog");

            Assert.False(vm.Communities.IsChatOpen);
        }
        finally { vm.Dispose(); }
    }

    // Every test below moves the shared LocalizationService singleton, so they run on the UI
    // thread like the rest of the suite: a language change re-evaluates bindings of views that
    // other classes may still have mounted.
    [AvaloniaFact]
    public async Task Publishing_a_local_pack_uses_the_signed_publisher_and_keeps_the_slug()
    {
        string root = TestAccounts.TempPath();
        var language = LocalizationService.Instance.CurrentLanguage;
        LocalizationService.Instance.CurrentLanguage = "pl-PL";
        var pack = Pack("Mój pakiet", new ModpackMod { Name = "Mod A", Version = "1" });
        new ModpackStore(root).Save(pack);
        var publisher = new StubPublisher();
        var vm = new ModpackCatalogViewModel(Game(), root, new StubApi(),
            new GatedInstaller(Task.CompletedTask), autoLoad: false, publisher: publisher);
        try
        {
            vm.SelectedPack = vm.LocalPacks.Single(p => p.Name == pack.Name);
            Assert.True(vm.HasPublishAction);
            Assert.True(vm.CanPublish);

            await vm.PublishCommand.ExecuteAsync(null);

            Assert.Single(publisher.Requests);
            Assert.Equal("moj-pakiet", publisher.Requests[0].Slug);
            Assert.True(publisher.Requests[0].CreateNew);
            Assert.Contains("moj-pakiet", vm.PublishMessage);
            Assert.Contains("3", vm.PublishMessage);
            // The slug survives a reload, so a second publication adds a version to the same pack.
            Assert.Equal("moj-pakiet", new ModpackStore(root).ForGame("among-us").Single(p => p.Name == pack.Name).Slug);

            vm.ShowPublic = true;
            Assert.False(vm.HasPublishAction);
        }
        finally
        {
            LocalizationService.Instance.CurrentLanguage = language;
            vm.Dispose();
            if (Directory.Exists(root)) Directory.Delete(root, true);
        }
    }

    [AvaloniaFact]
    public async Task Publication_reports_failure_without_losing_the_local_pack()
    {
        string root = TestAccounts.TempPath();
        var language = LocalizationService.Instance.CurrentLanguage;
        LocalizationService.Instance.CurrentLanguage = "en";
        var publisher = new StubPublisher { Failure = new HttpRequestException("offline") };
        var vm = new ModpackCatalogViewModel(Game(), root, new StubApi(),
            new GatedInstaller(Task.CompletedTask), autoLoad: false, publisher: publisher);
        try
        {
            var pack = Pack("Offline pack", new ModpackMod { Name = "Mod A", Version = "1" });
            vm.SelectedPack = pack;
            await vm.PublishCommand.ExecuteAsync(null);

            Assert.Equal(LocalizationService.Instance["Catalog.PublishFailed"], vm.PublishMessage);
            Assert.Null(pack.Slug);
            Assert.False(vm.IsPublishing);

            vm.SelectedPack = Pack("Empty pack");
            await vm.PublishCommand.ExecuteAsync(null);
            Assert.Equal(LocalizationService.Instance["Catalog.PublishInvalid"], vm.PublishMessage);
            // An empty pack never reaches the network.
            Assert.Single(publisher.Requests);
        }
        finally
        {
            LocalizationService.Instance.CurrentLanguage = language;
            vm.Dispose();
            if (Directory.Exists(root)) Directory.Delete(root, true);
        }
    }

    [AvaloniaFact]
    public async Task Profile_page_publishes_the_active_profile_snapshot()
    {
        string root = TestAccounts.TempPath();
        var language = LocalizationService.Instance.CurrentLanguage;
        LocalizationService.Instance.CurrentLanguage = "pl-PL";
        var publisher = new RecordingPublisher();
        try
        {
            TestCatalog.Seed(root);
            var profile = new ProfileStore(root).AddProfile("among-us", "Mój profil",
                [new ModEntry { Name = "Mod A", Version = "1.2" }, new ModEntry { Name = "Off", Version = "1", Enabled = false }]);
            var vm = new ProfilesViewModel(Game(), () => { }, root, publisher: publisher);
            vm.SelectCommand.Execute(vm.Profiles.Single(item => item.Id == profile.Id));
            Assert.True(vm.CanPublish);

            await vm.PublishProfileCommand.ExecuteAsync(null);

            // PAK-155: the same package contract as the catalog: catalog full name, source and id.
            var (pack, slug, createNew) = publisher.Requests.Single();
            Assert.Equal("moj-profil", slug);
            Assert.True(createNew);
            Assert.Equal("among-us", pack.GameId);
            Assert.Equal("Mój profil", pack.Name);
            var item = Assert.Single(pack.Items);
            Assert.Equal(("Owner-Mod_A", "1.2", "thunderstore", TestCatalog.ModAId), (item.Name, item.Version, item.Source, item.ModId));
            Assert.Contains("moj-profil", vm.ShareStatus);

            publisher.Failure = new ModpackPublishException(409, "COMPATIBILITY_BLOCKED");
            await vm.PublishProfileCommand.ExecuteAsync(null);
            Assert.Equal(LocalizationService.Instance["Catalog.PublishError.COMPATIBILITY_BLOCKED"], vm.ShareStatus);

            publisher.Failure = new HttpRequestException("offline");
            await vm.PublishProfileCommand.ExecuteAsync(null);
            Assert.Equal(LocalizationService.Instance["Profiles.PublishFailed"], vm.ShareStatus);
        }
        finally { LocalizationService.Instance.CurrentLanguage = language; if (Directory.Exists(root)) Directory.Delete(root, true); }
    }

    // PAK-155: a profile mod the catalog does not know is named, and nothing is sent.
    [AvaloniaFact]
    public async Task A_profile_with_a_mod_outside_the_catalog_is_not_published()
    {
        string root = TestAccounts.TempPath();
        var publisher = new RecordingPublisher();
        try
        {
            TestCatalog.Seed(root);
            var profile = new ProfileStore(root).AddProfile("among-us", "Profil", [new ModEntry { Name = "Nieznany mod", Version = "1" }]);
            var vm = new ProfilesViewModel(Game(), () => { }, root, publisher: publisher);
            vm.SelectCommand.Execute(vm.Profiles.Single(item => item.Id == profile.Id));
            await vm.PublishProfileCommand.ExecuteAsync(null);
            Assert.Empty(publisher.Requests);
            Assert.Equal(string.Format(LocalizationService.Instance["Profiles.PublishUnresolved"], "Nieznany mod"), vm.ShareStatus);
        }
        finally { if (Directory.Exists(root)) Directory.Delete(root, true); }
    }

    [Fact]
    public void Profile_history_keeps_the_newest_hundred_snapshots_of_a_profile()
    {
        string root = TestAccounts.TempPath();
        var store = new ProfileHistoryStore(root);
        try
        {
            for (int i = 1; i <= 102; i++)
                store.Record("among-us", new GameProfile
                {
                    Id = "pinned",
                    Name = "Pinned",
                    Mods = [new ModEntry { Name = "Mod", Version = i.ToString(CultureInfo.InvariantCulture) }]
                });

            var history = store.For("among-us", "pinned");
            Assert.Equal(100, history.Count);
            Assert.Equal("102", history[^1].Snapshot.Mods[0].Version);
            Assert.Equal("3", history[0].Snapshot.Mods[0].Version);
            // The cap is on disk too, so the file stops growing after a hundred visits.
            Assert.Equal(100, new ProfileHistoryStore(root).For("among-us", "pinned").Count);
        }
        finally { if (Directory.Exists(root)) Directory.Delete(root, true); }
    }

    [Fact]
    public async Task Device_registration_is_remembered_by_fingerprint_and_not_repeated()
    {
        string root = TestAccounts.TempPath();
        var secrets = new Phaket.Core.Tests.InMemorySecretStore();
        await secrets.SetAsync(DeviceKeyStore.SecretKey, new byte[32], TestContext.Current.CancellationToken);
        var keys = new DeviceKeyStore(secrets, Path.Combine(root, "settings.json"));
        string fingerprint = (await keys.GetPublicIdentityAsync(TestContext.Current.CancellationToken)).Fingerprint[..8];
        var paths = new List<string>();
        var identity = new DeviceIdentityServices(keys, new DeviceKeySigner(keys, registerBeforeSigning: false),
            () => new RegistrationHandler(fingerprint, paths));

        await identity.RegisterDeviceAsync("https://register.example.test/", TestContext.Current.CancellationToken);
        await identity.RegisterDeviceAsync("https://register.example.test/", TestContext.Current.CancellationToken);

        Assert.Equal("/devices", Assert.Single(paths));
        Directory.Delete(root, true);
    }

    // PAK-160: a withdrawn (or someone else's) slug stays reserved on the server, so a new entry for
    // the same name takes the next free suffix instead of failing on PACKAGE_SLUG_TAKEN.
    [Fact]
    public async Task A_taken_slug_publishes_a_new_entry_under_the_next_suffix()
    {
        var publisher = new RecordingPublisher();
        var pack = new ModpackDefinition { Name = "P", GameId = "valheim" };
        Assert.Equal("p", (await ModpackPublishGateway.PublishAsync(publisher, pack, "p", true)).Slug);
        Assert.Equal("p-2", (await ModpackPublishGateway.PublishAsync(publisher, pack, "p", true)).Slug);
        Assert.Equal("p", (await ModpackPublishGateway.PublishAsync(publisher, pack, "p", false)).Slug);
    }

    // PAK-160: the owner withdraws a published pack after one confirmation; the pack stays local.
    [AvaloniaFact]
    public async Task A_published_pack_is_withdrawn_after_confirmation_and_stays_local()
    {
        string root = TestAccounts.TempPath();
        var language = LocalizationService.Instance.CurrentLanguage;
        var publisher = new StubPublisher();
        try
        {
            LocalizationService.Instance.CurrentLanguage = "pl-PL";
            var pack = Pack("Mój pakiet", new ModpackMod { Name = "Mod A", Version = "1" });
            pack.Slug = "moj-pakiet";
            pack.PublicVersion = 2;
            new ModpackStore(root).Save(pack);
            var vm = new ModpackCatalogViewModel(Game(), root, new StubApi(),
                new GatedInstaller(Task.CompletedTask), autoLoad: false, publisher: publisher);
            vm.SelectedPack = vm.LocalPacks.First();
            Assert.True(vm.CanWithdraw);

            var window = new Window { Width = 1280, Height = 800, Content = new ModpackCatalogView { DataContext = vm } };
            window.Show();
            vm.AskWithdrawCommand.Execute(null);
            Dispatcher.UIThread.RunJobs();
            Assert.True(vm.IsWithdrawConfirmOpen);
            Assert.Empty(publisher.Withdrawn);
            Directory.CreateDirectory(RenderArtifacts.Directory);
            using (var frame = window.CaptureRenderedFrame())
                frame!.Save(RenderArtifacts.Path("160-withdraw-confirm.png"), PngBitmapEncoderOptions.Default);

            await vm.ConfirmWithdrawCommand.ExecuteAsync(null);
            Assert.Equal(["moj-pakiet"], publisher.Withdrawn);
            Assert.Equal(LocalizationService.Instance["Catalog.WithdrawDone"], vm.PublishMessage);
            Assert.False(vm.CanWithdraw);
            var saved = Assert.Single(new ModpackStore(root).ForGame(vm.LocalPacks.First().GameId));
            Assert.Equal((null, (int?)null), (saved.Slug, saved.PublicVersion));
            window.Close();
        }
        finally { LocalizationService.Instance.CurrentLanguage = language; if (Directory.Exists(root)) Directory.Delete(root, true); }
    }

    [AvaloniaFact]
    public async Task Publish_action_is_rendered_in_my_modpacks_at_1280x800()
    {
        string root = TestAccounts.TempPath();
        var language = LocalizationService.Instance.CurrentLanguage;
        var publisher = new StubPublisher();
        try
        {
            LocalizationService.Instance.CurrentLanguage = "pl-PL";
            new ModpackStore(root).Save(Pack("Mój pakiet", new ModpackMod { Name = "Mod A", Version = "1" }));
            var vm = new ModpackCatalogViewModel(Game(), root, new StubApi(),
                new GatedInstaller(Task.CompletedTask), autoLoad: false, publisher: publisher);
            vm.SelectedPack = vm.LocalPacks.First();

            var window = new Window { Width = 1280, Height = 800, Content = new ModpackCatalogView { DataContext = vm } };
            window.Show();
            Dispatcher.UIThread.RunJobs();

            var button = window.GetVisualDescendants().OfType<Button>().Single(b => Equals(b.Command, vm.PublishCommand));
            Assert.True(button.IsEffectivelyVisible);
            Assert.True(button.IsEnabled);
            Assert.Equal("Opublikuj w katalogu", button.Content);
            Assert.Equal("Opublikuj w katalogu", AutomationProperties.GetName(button));

            Directory.CreateDirectory(RenderArtifacts.Directory);
            using (var frame = window.CaptureRenderedFrame())
                frame!.Save(RenderArtifacts.Path("43-publish.png"), PngBitmapEncoderOptions.Default);

            await vm.PublishCommand.ExecuteAsync(null);
            Dispatcher.UIThread.RunJobs();
            Assert.Contains("Opublikowano jako moj-pakiet · wersja 3.", vm.PublishMessage);
            window.Close();
            vm.Dispose();
        }
        finally { LocalizationService.Instance.CurrentLanguage = language; if (Directory.Exists(root)) Directory.Delete(root, true); }
    }

    [AvaloniaFact]
    public void Neutral_channel_names_are_translated_and_unknown_names_are_kept()
    {
        var language = LocalizationService.Instance.CurrentLanguage;
        var converter = ChannelNameConverter.Instance;
        var culture = CultureInfo.InvariantCulture;
        try
        {
            LocalizationService.Instance.CurrentLanguage = "pl-PL";
            Assert.Equal("Ogólny", converter.Convert("general", typeof(string), null, culture));
            Assert.Equal("Pomoc", converter.Convert(" Help ", typeof(string), null, culture));
            Assert.Equal("modding", converter.Convert("modding", typeof(string), null, culture));
            LocalizationService.Instance.CurrentLanguage = "en";
            Assert.Equal("General", converter.Convert("general", typeof(string), null, culture));
            Assert.Equal("Help", converter.Convert("help", typeof(string), null, culture));
        }
        finally { LocalizationService.Instance.CurrentLanguage = language; }
    }
}
