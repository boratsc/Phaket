using Avalonia.Headless.XUnit;
using Avalonia.Threading;
using Phaket.Core.Execution;
using Phaket.Models;
using Phaket.Services;
using Phaket.ViewModels;

namespace Phaket.Tests;

// PAK-147 review of PAK-149: a run (an install of a plan) belongs to the pack and the game it was
// started for. Its answer is applied only to that choice, and a pack or game change stops it. One
// contract, no exceptions: once the run's token is cancelled (the user's stop or another choice),
// its late answer writes no store record and changes no page state - a service that ignores its
// token may still be writing, so the busy fact stays until the run really ended, and a stop is
// never turned into a success, a failure or a retry. Fixtures and a temp app data only: no
// network, no Steam, no real game.
public sealed class Pak149RunContextTests
{
    private sealed class FakeApi : IModpackApiClient
    {
        public Task<ModpackSearchPage> SearchAsync(string gameId, string? query, string? cursor = null,
            CancellationToken cancellationToken = default) => Task.FromResult(new ModpackSearchPage([], null, false));
        public Task<ModpackDefinition?> GetAsync(string slug, CancellationToken cancellationToken = default) =>
            Task.FromResult<ModpackDefinition?>(null);
    }

    // An install answered on the test's terms, whatever its token says (a tool may ignore its
    // stop). Its prepare answers a plan the page offers, so the confirmation is the entry tested.
    private sealed class AnswerWhenToldInstaller : IModpackInstallService
    {
        private readonly List<TaskCompletionSource<ModpackInstallResult>> runs = [];
        private readonly List<ModpackDefinition> asked = [];
        private readonly List<CancellationToken> tokens = [];
        private int prepared;

        public int Runs => runs.Count;
        public int PreparedRuns => prepared;
        public CancellationToken TokenOf(int run) => tokens[run - 1];
        public ModpackDefinition AskedPackOf(int run) => asked[run - 1];

        public Task<ModpackInstallPlan> PrepareAsync(GameCatalogItem game, ModpackDefinition pack,
            CancellationToken cancellationToken = default)
        {
            prepared++;
            return Task.FromResult(new ModpackInstallPlan("test", ["plan"], [], ReadyForExecution: true));
        }

        public Task<ModpackInstallResult> InstallAsync(GameCatalogItem game, ModpackDefinition pack,
            ModpackInstallPlan plan, IProgress<double>? progress = null, CancellationToken cancellationToken = default)
        {
            asked.Add(pack);
            tokens.Add(cancellationToken);
            var answer = new TaskCompletionSource<ModpackInstallResult>(TaskCreationOptions.RunContinuationsAsynchronously);
            runs.Add(answer);
            return answer.Task;
        }

        public void Answer(int run, ModpackInstallResult result) => runs[run - 1].TrySetResult(result);
        public void Fail(int run, Exception error) => runs[run - 1].TrySetException(error);
    }

    private static GameCatalogItem Game(string slug = "among-us") =>
        new(GameDefinitions.LoadAll().First(g => g.Slug == slug), "", "");

    private static ModpackDefinition Pack(string name, string gameId = "among-us") => new()
    {
        Id = name, Name = name, Author = "Local author", GameId = gameId, Version = "1.0.0",
        Items = [new ModpackMod { Name = name + " mod", Version = "1", Source = "thunderstore" }]
    };

    private static ModpackCatalogViewModel Catalog(IModpackInstallService installer, string root) =>
        new(Game(), root, new FakeApi(), installer, autoLoad: false);

    private static async Task SettleAsync()
    {
        for (var i = 0; i < 20; i++)
        {
            Dispatcher.UIThread.RunJobs();
            await Task.Delay(5);
        }
        Dispatcher.UIThread.RunJobs();
    }

    // Every pack the store writes down for this game.
    private static string[] StoredPacks(string root) =>
        new ModpackStore(root).ForGame("among-us").Select(pack => pack.Name).ToArray();

    // The page reads and shows the pack's plan (the gate is open, its confirmation is offered).
    private static async Task ShowPlanAsync(ModpackCatalogViewModel vm, ModpackDefinition pack)
    {
        vm.SelectedPack = pack;
        await vm.StartInstallCommand.ExecuteAsync(null);
        await SettleAsync();
        Assert.True(vm.IsPlanOpen, vm.InstallErrorKey);
        Assert.True(vm.CanConfirmPlan);
    }

    // The confirmation of the shown plan, started and left open on the service.
    private static async Task ConfirmShownPlanAsync(ModpackCatalogViewModel vm, ModpackDefinition pack)
    {
        await ShowPlanAsync(vm, pack);
        _ = vm.ConfirmInstallCommand.ExecuteAsync(null);
        for (var waited = 0; waited < 500 && !vm.IsInstallRunning; waited++)
        {
            Dispatcher.UIThread.RunJobs();
            await Task.Delay(10);
        }
        Assert.True(vm.IsInstallRunning, "the confirmation never started the run");
        Assert.True(vm.IsProgressOpen);
        Assert.False(vm.IsPlanOpen);
    }

    // The run was started for A; A's own answer arrives after B was chosen. The choice change
    // stopped the run, so its answer writes nothing at all - no record of A, no line over B.
    [AvaloniaFact]
    public async Task A_success_after_the_choice_changed_writes_nothing()
    {
        string root = TestAccounts.TempPath();
        var installer = new AnswerWhenToldInstaller();
        var vm = Catalog(installer, root);
        try
        {
            var a = Pack("Pack A");
            var b = Pack("Pack B");
            await ConfirmShownPlanAsync(vm, a);
            Assert.Same(a, installer.AskedPackOf(1));

            vm.SelectedPack = b;
            installer.Answer(1, new ModpackInstallResult(true, "created-profile", null));
            await SettleAsync();

            Assert.True(installer.TokenOf(1).IsCancellationRequested, "the run of A continued after B was chosen");
            Assert.False(vm.IsInstallRunning);
            Assert.False(vm.IsProgressOpen);
            Assert.Empty(StoredPacks(root));
            Assert.DoesNotContain(vm.LocalPacks, pack => pack.Name == a.Name);
            Assert.Null(vm.StatusKey);
            Assert.False(vm.IsPlanOpen);
            Assert.False(vm.IsFailureOpen);
        }
        finally
        {
            vm.Dispose();
            if (Directory.Exists(root)) Directory.Delete(root, true);
        }
    }

    // A token nobody cancelled that answers with a cancel is the connection's own timeout: the
    // page says the run failed and offers the retry, never the words of a stop.
    [AvaloniaFact]
    public async Task A_timeout_of_an_uncancelled_run_is_a_failure_to_retry()
    {
        string root = TestAccounts.TempPath();
        var installer = new AnswerWhenToldInstaller();
        var vm = Catalog(installer, root);
        try
        {
            await ConfirmShownPlanAsync(vm, Pack("Pack A"));
            Assert.False(installer.TokenOf(1).IsCancellationRequested);

            installer.Fail(1, new TaskCanceledException(
                "The request was canceled due to the configured HttpClient.Timeout of 100 seconds elapsing."));
            await SettleAsync();

            Assert.False(installer.TokenOf(1).IsCancellationRequested);
            Assert.True(vm.IsFailureOpen);
            Assert.Equal("Catalog.InstallFailed", vm.InstallErrorKey);
            Assert.NotEqual("Catalog.InstallCancelled", vm.InstallErrorKey);
            Assert.False(vm.IsFailureFinal);
            Assert.Equal(LocalizationService.Instance["Catalog.Retry"], vm.RetryLabel);
            Assert.False(vm.IsProgressOpen);
            // The same plan may be asked again: the failure kept it.
            Assert.True(vm.CanConfirmPlan);
        }
        finally
        {
            vm.Dispose();
            if (Directory.Exists(root)) Directory.Delete(root, true);
        }
    }

    // The user stopped the install (the progress gate's own stop) and the service answers anyway:
    // the stop stays the page's words, and nothing of that answer is written - no store record.
    [AvaloniaFact]
    public async Task A_stopped_run_answered_by_a_service_that_ignores_the_token_keeps_the_stop()
    {
        string root = TestAccounts.TempPath();
        var installer = new AnswerWhenToldInstaller();
        var vm = Catalog(installer, root);
        try
        {
            await ConfirmShownPlanAsync(vm, Pack("Pack A"));

            vm.CancelPlanCommand.Execute(null);
            Assert.True(installer.TokenOf(1).IsCancellationRequested);
            Assert.True(vm.IsFailureOpen);
            Assert.Equal("Catalog.InstallCancelled", vm.InstallErrorKey);
            Assert.True(vm.IsFailureFinal);
            Assert.False(vm.IsProgressOpen);

            // The service answers although it was stopped: the page does not turn that into a
            // success, a profile or a file.
            installer.Answer(1, new ModpackInstallResult(true, "created-profile", null));
            await SettleAsync();

            Assert.False(vm.IsInstallRunning);
            Assert.False(vm.IsProgressOpen);
            Assert.False(vm.IsPlanOpen);
            Assert.Equal("Catalog.InstallCancelled", vm.InstallErrorKey);
            Assert.Empty(StoredPacks(root));
            Assert.Null(vm.StatusKey);
        }
        finally
        {
            vm.Dispose();
            if (Directory.Exists(root)) Directory.Delete(root, true);
        }
    }

    // A service that ignores its token and never answers must not leave the page offering a run:
    // the stop closes the progress at once and says its own words, while the busy fact stays until
    // that run really ended - a service may still be writing the pack it was started for, and a
    // second run of the same tree must never start beside it.
    [AvaloniaFact]
    public async Task A_stop_of_a_run_that_never_answers_closes_the_progress_at_once()
    {
        string root = TestAccounts.TempPath();
        var installer = new AnswerWhenToldInstaller();
        var vm = Catalog(installer, root);
        try
        {
            var a = Pack("Pack A");
            await ConfirmShownPlanAsync(vm, a);

            // Both stops the page offers while it works go through the same command.
            vm.CancelPlanCommand.Execute(null);
            Dispatcher.UIThread.RunJobs();
            Assert.False(vm.IsProgressOpen);
            Assert.True(vm.IsFailureOpen);
            Assert.Equal("Catalog.InstallCancelled", vm.InstallErrorKey);
            Assert.True(vm.IsFailureFinal);
            // The stop closed the progress, not the run: it is still open and may still write.
            Assert.True(vm.IsInstallRunning, "the page forgot a run the service never ended");
            Assert.False(vm.CanInstallButton, "a second run was offered beside an open one");

            // Close is the only way out of the panel: it never restarts the stopped run, and the
            // busy fact stays until that run really ended.
            vm.CloseFailureCommand.Execute(null);
            Assert.False(vm.IsFailureOpen);
            Assert.False(vm.CanInstallButton);
            Assert.True(vm.IsInstallRunning, "closing the panel released a run that may still write");
            Assert.Equal(1, installer.Runs);

            // The service ignores its stop and answers anyway: the page keeps the stop's words,
            // nothing of that answer is written, and only now the page is free again.
            installer.Answer(1, new ModpackInstallResult(true, "created-profile", null));
            await SettleAsync();
            Assert.False(vm.IsInstallRunning, "the late end of the run never released the page");
            // The stopped run's panel and words are its user's, not the page's: it was closed with
            // the stop, and its late end writes nothing at all.
            Assert.False(vm.IsFailureOpen);
            Assert.Null(vm.InstallErrorKey);
            Assert.Null(vm.StatusKey);
            Assert.Empty(StoredPacks(root));
        }
        finally
        {
            vm.Dispose();
            if (Directory.Exists(root)) Directory.Delete(root, true);
        }
    }

    // A failure of the previous choice is that pack's, never the new one's: the panel does not open
    // over the choice the page shows now.
    [AvaloniaFact]
    public async Task A_failure_of_the_previous_choice_never_opens_over_the_new_one()
    {
        string root = TestAccounts.TempPath();
        var installer = new AnswerWhenToldInstaller();
        var vm = Catalog(installer, root);
        try
        {
            var a = Pack("Pack A");
            var b = Pack("Pack B");
            await ConfirmShownPlanAsync(vm, a);

            vm.SelectedPack = b;
            installer.Fail(1, new IOException("the connection dropped"));
            await SettleAsync();

            Assert.False(vm.IsFailureOpen);
            Assert.Null(vm.InstallErrorKey);
            Assert.False(vm.IsInstallRunning);
            Assert.False(vm.IsProgressOpen);
            Assert.Equal(LocalizationService.Instance["Catalog.ReadyTitle"], vm.ReadyTitle);
            Assert.Empty(StoredPacks(root));
        }
        finally
        {
            vm.Dispose();
            if (Directory.Exists(root)) Directory.Delete(root, true);
        }
    }

    // Another page of the same pack asks the service for its own run while this page's run is
    // open: the answer of this page's run is this page's (its own plan, its own captured pack), so
    // the second page is not told about it and this page is never treated as a replacement.
    [AvaloniaFact]
    public async Task Another_pages_plan_is_not_this_pages_run_and_its_answer_is_not_shared()
    {
        string root = TestAccounts.TempPath();
        var installer = new AnswerWhenToldInstaller();
        var first = Catalog(installer, root);
        var second = Catalog(installer, root);
        try
        {
            var a = Pack("Pack A");
            await ConfirmShownPlanAsync(first, a);
            await ShowPlanAsync(second, a);
            Assert.NotSame(first.PendingPlanForTest, second.PendingPlanForTest);

            installer.Answer(1, new ModpackInstallResult(true, "created-profile", null));
            await SettleAsync();

            // The first page's own success: the pack its run was started for, once.
            Assert.False(first.IsInstallRunning);
            // StatusKey is a key the view localises (see SaveInstalledPack).
            Assert.Equal("Catalog.InstallSuccess", first.StatusKey);
            Assert.Equal([a.Name], StoredPacks(root));
            // The second page keeps its own gate and is told nothing of the first page's run.
            Assert.True(second.IsPlanOpen);
            Assert.False(second.IsInstallRunning);
            Assert.Null(second.StatusKey);
            Assert.False(second.IsFailureOpen);
            second.Dispose();
        }
        finally
        {
            first.Dispose();
            if (Directory.Exists(root)) Directory.Delete(root, true);
        }
    }

    // PAK-149 review: the panel of a final answer has one button, "Close". Pressing it closes the
    // panel and never restarts what was refused: the service is asked once, a late refusal of a
    // stopped run opens nothing, and the refusal's own words are not replaced by a stop.
    [AvaloniaFact]
    public async Task The_final_close_never_restarts_the_refused_run()
    {
        string root = TestAccounts.TempPath();
        var installer = new AnswerWhenToldInstaller();
        var vm = Catalog(installer, root);
        try
        {
            await ConfirmShownPlanAsync(vm, Pack("Pack A"));
            Assert.Equal(LocalizationService.Instance["Catalog.Retry"], vm.RetryLabel);

            // A stop of this run: the panel's one button now says "Close", and it is the final
            // answer of that run.
            vm.CancelPlanCommand.Execute(null);
            Assert.True(vm.IsFailureFinal);
            Assert.Equal(LocalizationService.Instance["Catalog.Close"], vm.RetryLabel);
            Assert.Equal(1, installer.Runs);

            // A refused result arrives although the run was stopped: the stop stays the fact.
            installer.Answer(1, new ModpackInstallResult(false, "", "Catalog.InstallFailed"));
            await SettleAsync();
            Assert.Equal(1, installer.Runs);
            Assert.Equal("Catalog.InstallCancelled", vm.InstallErrorKey);
            Assert.Equal(LocalizationService.Instance["Catalog.InstallCancelled"], vm.InstallErrorText);
            Assert.True(vm.IsFailureFinal);
            Assert.False(vm.IsProgressOpen);
            Assert.Empty(StoredPacks(root));

            // The final button only closes: no plan is read and no second run starts.
            await vm.RetryInstallCommand.ExecuteAsync(null);
            await SettleAsync();
            Assert.False(vm.IsFailureOpen);
            Assert.Equal(1, installer.Runs);
            Assert.Equal(1, installer.PreparedRuns);
            Assert.False(vm.IsPlanPreparing);
        }
        finally
        {
            vm.Dispose();
            if (Directory.Exists(root)) Directory.Delete(root, true);
        }
    }

    // PAK-149 review: the same final close made while the stopped run is still open. The panel
    // closes either way and nothing is restarted, while the busy fact keeps its own end: the page
    // is never offered a run beside one that may still be writing (see the test above for the
    // same fact once the run has ended).
    [AvaloniaFact]
    public async Task The_final_close_closes_the_panel_of_a_run_that_is_still_running()
    {
        string root = TestAccounts.TempPath();
        var installer = new AnswerWhenToldInstaller();
        var vm = Catalog(installer, root);
        try
        {
            var a = Pack("Pack A");
            await ConfirmShownPlanAsync(vm, a);
            vm.CancelPlanCommand.Execute(null);
            Assert.True(vm.IsFailureFinal);
            Assert.True(vm.IsInstallRunning, "the stop released a run the service never ended");

            await vm.RetryInstallCommand.ExecuteAsync(null);
            Assert.False(vm.IsFailureOpen);
            Assert.True(vm.IsInstallRunning, "the final close released a run that may still write");
            Assert.False(vm.CanInstallButton);
            Assert.Equal(1, installer.Runs);
            Assert.Equal(1, installer.PreparedRuns);

            // The run's answer is still its own end: nothing of it is written, and only that end
            // frees the page.
            installer.Answer(1, new ModpackInstallResult(true, "created-profile", null));
            await SettleAsync();
            Assert.False(vm.IsInstallRunning);
            Assert.False(vm.IsFailureOpen);
            Assert.Null(vm.InstallErrorKey);
            Assert.Empty(StoredPacks(root));
            Assert.Null(vm.StatusKey);
            Assert.Equal(1, installer.Runs);
        }
        finally
        {
            vm.Dispose();
            if (Directory.Exists(root)) Directory.Delete(root, true);
        }
    }

    // PAK-149 review: a pack change stops the run it started. Its late success writes nothing on
    // the new choice (that pack is not saved, nothing is written on B), and the busy fact stays
    // until the run really ended, so no second run starts beside one that may still be writing.
    [AvaloniaFact]
    public async Task A_choice_change_stops_the_run_and_its_late_success_writes_nothing()
    {
        string root = TestAccounts.TempPath();
        var installer = new AnswerWhenToldInstaller();
        var vm = Catalog(installer, root);
        try
        {
            var a = Pack("Pack A");
            var b = Pack("Pack B");
            await ConfirmShownPlanAsync(vm, a);

            vm.SelectedPack = b;
            Assert.True(installer.TokenOf(1).IsCancellationRequested, "the run of A continued after B was chosen");
            // The new choice is not offered a run beside the old one, and the stop is not its words.
            Assert.True(vm.IsInstallRunning);
            Assert.False(vm.CanInstallButton);
            Assert.False(vm.IsFailureOpen);

            installer.Answer(1, new ModpackInstallResult(true, "created-profile", null));
            await SettleAsync();
            Assert.False(vm.IsInstallRunning);
            // A success of the run the user already left installs nothing: the page never said it
            // would write that pack, and nothing of A is saved or shown over B.
            Assert.Empty(StoredPacks(root));
            Assert.Null(vm.StatusKey);
            Assert.False(vm.IsFailureOpen);
            Assert.False(vm.IsPlanOpen);
            Assert.False(vm.CanConfirmPlan);
            // The page is usable again: every run the service was asked for is this test's.
            Assert.Equal(1, installer.Runs);
        }
        finally
        {
            vm.Dispose();
            if (Directory.Exists(root)) Directory.Delete(root, true);
        }
    }

    // PAK-149 review: a stop keeps only what it can vouch for. The stop's words stay on the page,
    // its late success is not saved (a service that ignores its token wrote a pack nobody recorded:
    // see the unit's atomic contract), and the button that only closes never starts anything.
    [AvaloniaFact]
    public async Task A_stopped_run_that_finished_its_work_keeps_the_stop_and_saves_nothing()
    {
        string root = TestAccounts.TempPath();
        var installer = new AnswerWhenToldInstaller();
        var vm = Catalog(installer, root);
        try
        {
            var a = Pack("Pack A");
            await ConfirmShownPlanAsync(vm, a);
            vm.CancelPlanCommand.Execute(null);
            Assert.True(installer.TokenOf(1).IsCancellationRequested);
            Assert.Equal("Catalog.InstallCancelled", vm.InstallErrorKey);
            Assert.True(vm.IsInstallRunning);

            installer.Answer(1, new ModpackInstallResult(true, "created-profile", null));
            await SettleAsync();
            Assert.False(vm.IsInstallRunning);
            Assert.Equal("Catalog.InstallCancelled", vm.InstallErrorKey);
            Assert.True(vm.IsFailureFinal);
            Assert.Empty(StoredPacks(root));
            Assert.Null(vm.StatusKey);

            await vm.RetryInstallCommand.ExecuteAsync(null);
            await SettleAsync();
            Assert.False(vm.IsFailureOpen);
            Assert.Equal(1, installer.Runs);
            Assert.Empty(StoredPacks(root));
        }
        finally
        {
            vm.Dispose();
            if (Directory.Exists(root)) Directory.Delete(root, true);
        }
    }

    // A local pack whose record is already in the store, made by an earlier session: the copy the
    // page shows is a different instance from the stored one, as a save would have left it.
    private static ModpackDefinition ExistingPack(string name, string id, params ModpackMod[] mods) => new()
    {
        Id = id, Name = name, Author = "Local author", GameId = "among-us", Version = "1.0.0", Items = [.. mods]
    };

    // Records made before this change keep their ids as they are ("local-<name>" here), and nothing
    // is migrated: a store that holds such a record is left as it is, and installing that pack again
    // rewrites no record of another pack and adds none under the same name.
    [AvaloniaFact]
    public async Task Records_made_before_are_left_alone_and_their_id_is_never_reused()
    {
        string root = TestAccounts.TempPath();
        var installer = new AnswerWhenToldInstaller();
        var vm = new ModpackCatalogViewModel(Game(), root, new FakeApi(), installer, autoLoad: false);
        try
        {
            // A record made by an earlier session, still keyed by its name.
            new ModpackStore(root).Save(ExistingPack("Pack A", "local-Pack A",
                new ModpackMod { Name = "Pack A mod", Version = "1", Source = "thunderstore" }));

            // The pack of that name is installed now: that record is not overwritten, and the run
            // writes its own, under the id the stored pack carries.
            var a = Pack("Pack A");
            await ConfirmShownPlanAsync(vm, a);
            installer.Answer(1, new ModpackInstallResult(true, "created-profile", null));
            await SettleAsync();

            var stored = new ModpackStore(root).ForGame("among-us");
            Assert.Equal(2, stored.Count);
            Assert.Single(stored, pack => pack.Id == "local-Pack A");
            Assert.Single(stored, pack => pack.Id == a.Id);
            Assert.Equal(a.Name, stored.Single(pack => pack.Id != "local-Pack A").Name);
            Assert.All(stored, pack => Assert.True(pack.Id.Length <= 100, pack.Id));
        }
        finally
        {
            vm.Dispose();
            if (Directory.Exists(root)) Directory.Delete(root, true);
        }
    }

    // Two packs of one id are one record (the store keys on the id), so an install of one of them
    // does not add a record beside the other: an install leaves one record of that id.
    [AvaloniaFact]
    public async Task An_install_of_a_stored_pack_leaves_one_record_of_its_id()
    {
        string root = TestAccounts.TempPath();
        var installer = new AnswerWhenToldInstaller();
        var first = ExistingPack("Pack Z", "pack-z",
            new ModpackMod { Name = "Pack Z mod", Version = "1", Source = "thunderstore" });
        new ModpackStore(root).Save(first);
        var vm = new ModpackCatalogViewModel(Game(), root, new FakeApi(), installer, autoLoad: false);
        try
        {
            // The page shows the store's own clone: no handle to the instance the test saved.
            var read = Assert.Single(vm.LocalPacks, pack => pack.Id == "pack-z");
            Assert.NotSame(first, read);
            await ConfirmShownPlanAsync(vm, read);
            installer.Answer(1, new ModpackInstallResult(true, "created-profile", null));
            await SettleAsync();

            var stored = new ModpackStore(root).ForGame("among-us");
            var saved = Assert.Single(stored);
            Assert.Equal(read.Id, saved.Id);
            Assert.Equal("pack-z", saved.Id);
            Assert.Equal(first.Name, saved.Name);
        }
        finally
        {
            vm.Dispose();
            if (Directory.Exists(root)) Directory.Delete(root, true);
        }
    }

    // Two local packs of the same name are two packs, each with its own id: each install rewrites
    // its own record, and neither overwrites, shares or steals the other's.
    [AvaloniaFact]
    public async Task Two_packs_of_the_same_name_leave_two_records()
    {
        string root = TestAccounts.TempPath();
        var installer = new AnswerWhenToldInstaller();
        var vm = new ModpackCatalogViewModel(Game(), root, new FakeApi(), installer, autoLoad: false);
        try
        {
            var first = Pack("Pack A");
            var second = Pack("Pack A");
            second.Id = "pack-a-second";
            second.Author = "Another author";
            Assert.NotSame(first, second);
            Assert.NotEqual(first.Id, second.Id);

            await ConfirmShownPlanAsync(vm, first);
            installer.Answer(1, new ModpackInstallResult(true, "created-profile", null));
            await SettleAsync();
            await ConfirmShownPlanAsync(vm, second);
            installer.Answer(2, new ModpackInstallResult(true, "created-profile", null));
            await SettleAsync();

            var stored = new ModpackStore(root).ForGame("among-us");
            Assert.Equal(2, stored.Count);
            Assert.Equal(["Pack A", "pack-a-second"], stored.Select(pack => pack.Id).OrderBy(id => id, StringComparer.Ordinal).ToArray());
            Assert.Equal(["Another author", "Local author"], stored.Select(pack => pack.Author).OrderBy(author => author, StringComparer.Ordinal).ToArray());
        }
        finally
        {
            vm.Dispose();
            if (Directory.Exists(root)) Directory.Delete(root, true);
        }
    }

    // The record's id is not the title: a long name is saved and read back whole, and that name is
    // no part of the id that stores it.
    [AvaloniaFact]
    public async Task A_long_title_is_saved_whole_under_an_id_of_its_own()
    {
        string root = TestAccounts.TempPath();
        var installer = new AnswerWhenToldInstaller();
        var vm = new ModpackCatalogViewModel(Game(), root, new FakeApi(), installer, autoLoad: false);
        try
        {
            var longName = new string('P', 100);
            var a = Pack(longName);
            // The long title is not the id: this fixture's record is stored under one of its own.
            a.Id = "pack-a-long-title";
            await ConfirmShownPlanAsync(vm, a);
            installer.Answer(1, new ModpackInstallResult(true, "created-profile", null));
            await SettleAsync();

            var saved = Assert.Single(new ModpackStore(root).ForGame("among-us"));
            Assert.Equal(longName, saved.Name);
            Assert.Equal(a.Id, saved.Id);
            Assert.DoesNotContain(longName, saved.Id, StringComparison.Ordinal);
            Assert.DoesNotContain(vm.LocalPacks, pack => pack.Id.StartsWith("local-", StringComparison.Ordinal));
        }
        finally
        {
            vm.Dispose();
            if (Directory.Exists(root)) Directory.Delete(root, true);
        }
    }

    // A local pack is saved under one id, so two installs of the same pack leave one record; the
    // record is rewritten, not added beside itself.
    [AvaloniaFact]
    public async Task A_pack_without_a_slug_is_saved_under_one_stable_id()
    {
        string root = TestAccounts.TempPath();
        var installer = new AnswerWhenToldInstaller();
        var vm = Catalog(installer, root);
        try
        {
            var a = Pack("Pack A");
            Assert.Null(a.Slug);
            await ConfirmShownPlanAsync(vm, a);
            installer.Answer(1, new ModpackInstallResult(true, "created-profile", null));
            await SettleAsync();
            Assert.Equal([a.Name], StoredPacks(root));

            // The same pack installed again (a player ran it twice): still one record.
            vm.SelectedPack = a;
            await ConfirmShownPlanAsync(vm, a);
            installer.Answer(2, new ModpackInstallResult(true, "created-profile", null));
            await SettleAsync();
            Assert.Equal([a.Name], StoredPacks(root));
            Assert.Single(vm.LocalPacks, pack => pack.Name == a.Name);
        }
        finally
        {
            vm.Dispose();
            if (Directory.Exists(root)) Directory.Delete(root, true);
        }
    }

    // The stored pack is installed twice, from the list as the page shows it: no record is added
    // beside the first one (the page never mints a second id for a stored pack).
    [AvaloniaFact]
    public async Task A_pack_read_back_from_the_store_keeps_one_record_across_installs()
    {
        string root = TestAccounts.TempPath();
        var installer = new AnswerWhenToldInstaller();
        // An install of any pack writes its record, as the runs below expect.
        new ModpackStore(root).Save(ExistingPack("Pack Z", "pack-z",
            new ModpackMod { Name = "Pack Z mod", Version = "1", Source = "thunderstore" }));
        var vm = new ModpackCatalogViewModel(Game(), root, new FakeApi(), installer, autoLoad: false);
        try
        {
            var read = Assert.Single(vm.LocalPacks, pack => pack.Id == "pack-z");
            await ConfirmShownPlanAsync(vm, read);
            installer.Answer(1, new ModpackInstallResult(true, "created-profile", null));
            await SettleAsync();
            Assert.Single(new ModpackStore(root).ForGame("among-us"), pack => pack.Name == "Pack Z");

            // The same pack installed again from the list the page shows: still one record of it.
            var again = Assert.Single(vm.LocalPacks, pack => pack.Id == "pack-z");
            await ConfirmShownPlanAsync(vm, again);
            installer.Answer(2, new ModpackInstallResult(true, "created-profile", null));
            await SettleAsync();
            Assert.Single(new ModpackStore(root).ForGame("among-us"), pack => pack.Name == "Pack Z");
        }
        finally
        {
            vm.Dispose();
            if (Directory.Exists(root)) Directory.Delete(root, true);
        }
    }
}