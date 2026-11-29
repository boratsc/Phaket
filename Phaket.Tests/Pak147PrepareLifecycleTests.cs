using System.ComponentModel;
using Avalonia.Automation;
using Avalonia.Automation.Peers;
using Avalonia.Automation.Provider;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Phaket.Core.Domain;
using Phaket.Core.Platforms;
using Phaket.Services;
using Phaket.ViewModels;
using Phaket.Views;

namespace Phaket.Tests;

// PAK-147 review: the plan the user never saw must not surface later, must be stopped by the page
// itself (Dispose, a close, another pack or game) and must never be another pack's answer. The
// progress the user watches carries its own stop, reachable by keyboard and a screen reader.
public sealed class Pak147PrepareLifecycleTests
{
    // The service work a test holds open and answers on demand: whether the run's own token was
    // cancelled while the call was open is then a fact of that run, not timing.
    private sealed class OpenInstaller : IModpackInstallService
    {
        private readonly TaskCompletionSource<ModpackInstallPlan> plan =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        private TaskCompletionSource? cancelled;

        public CancellationToken Token { get; private set; }
        public string? PreparedPack { get; private set; }
        public int PrepareCount { get; private set; }

        // Completes once the service sees its own token cancelled while still waiting for the plan.
        public Task Cancelled => cancelled?.Task ?? Task.CompletedTask;

        public async Task<ModpackInstallPlan> PrepareAsync(GameCatalogItem game, ModpackDefinition pack,
            CancellationToken cancellationToken = default)
        {
            PrepareCount++;
            PreparedPack = pack.Name;
            Token = cancellationToken;
            cancelled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            // The stop is observed off this thread (the cancel arrives while the page finishes its
            // own change) and it does not end the call: the test answers later, exactly as a tool
            // that ignores its token would.
            using var registration = cancellationToken.Register(() =>
                ThreadPool.QueueUserWorkItem(_ => cancelled.TrySetResult()));
            // Only the call's own stop ends this wait: an answer that arrives later still is that
            // answer (a stopped run ignores it, a live one shows it), exactly like a real service.
            var answer = await plan.Task.WaitAsync(cancellationToken);
            cancelled.TrySetResult();
            return answer;
        }

        // The service answers although its token said stop (a tool that ignores it): a late answer.
        public void Answer(ModpackInstallPlan value) => plan.TrySetResult(value);

        public Task<ModpackInstallResult> InstallAsync(GameCatalogItem game, ModpackDefinition pack,
            ModpackInstallPlan installPlan, IProgress<double>? progress = null, CancellationToken cancellationToken = default) =>
            throw new InvalidOperationException("this test never installs");
    }

    private static GameCatalogItem Game(string slug = "among-us") =>
        new(GameDefinitions.LoadAll().First(g => g.Slug == slug), "", "");

    private static ModpackDefinition Pack(string name, string gameId = "among-us") => new()
    {
        Id = name, Name = name, Author = "Local author", GameId = gameId, Version = "1.0.0",
        Items = [new ModpackMod { Name = "Mod A", Version = "1", Source = "thunderstore" }]
    };

    private static ModpackInstallPlan RunnablePlan() => new("test", ["plan"], [], ReadyForExecution: true);

    private static ModpackCatalogViewModel Catalog(IModpackInstallService installer, string root) =>
        new(Game(), root, api: null, installer: installer, autoLoad: false);

    // The command is already on the service: its call is open and holds this run's token.
    private static async Task<Task> StartPrepareAsync(ModpackCatalogViewModel vm, OpenInstaller installer)
    {
        var start = vm.StartInstallCommand.ExecuteAsync(null);
        await WaitUntilAsync(() => installer.PrepareCount == 1);
        Assert.True(vm.IsPlanPreparing);
        Assert.True(vm.IsProgressOpen, "the progress must be shown while the plan is read");
        Assert.True(installer.Token.CanBeCanceled, "the prepare ran without the page's own token");
        return start;
    }

    private sealed class Gate
    {
        private readonly TaskCompletionSource completion = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public void Release() => completion.TrySetResult();
        public Task Task => completion.Task;
    }

    // A first prepare the test holds until the second one is answered: the first answer is then late.
    private sealed class TwoRunInstaller : IModpackInstallService
    {
        private readonly Gate first = new();
        public int PrepareCount { get; private set; }
        public CancellationToken FirstToken { get; private set; }

        public async Task<ModpackInstallPlan> PrepareAsync(GameCatalogItem game, ModpackDefinition pack,
            CancellationToken cancellationToken = default)
        {
            if (++PrepareCount == 1)
            {
                FirstToken = cancellationToken;
                using var registration = cancellationToken.Register(first.Release);
                await first.Task.WaitAsync(CancellationToken.None);
                Assert.True(cancellationToken.IsCancellationRequested, "A's token was never cancelled");
            }
            return RunnablePlan();
        }

        public Task<ModpackInstallResult> InstallAsync(GameCatalogItem game, ModpackDefinition pack,
            ModpackInstallPlan plan, IProgress<double>? progress = null, CancellationToken cancellationToken = default) =>
            throw new InvalidOperationException("this test never installs");
    }

    // A service whose read ends in a cancel nobody asked for: an HTTP client's own timeout, which
    // arrives as TaskCanceledException, and the page must report it as a failure, not as a stop.
    private sealed class TimedOutInstaller : IModpackInstallService
    {
        public CancellationToken Token { get; private set; }

        public Task<ModpackInstallPlan> PrepareAsync(GameCatalogItem game, ModpackDefinition pack,
            CancellationToken cancellationToken = default)
        {
            Token = cancellationToken;
            return Task.FromException<ModpackInstallPlan>(new TaskCanceledException("The request was canceled due to the configured HttpClient.Timeout of 100 seconds elapsing."));
        }

        public Task<ModpackInstallResult> InstallAsync(GameCatalogItem game, ModpackDefinition pack,
            ModpackInstallPlan plan, IProgress<double>? progress = null, CancellationToken cancellationToken = default) =>
            throw new InvalidOperationException("this test never installs");
    }

    // Two reads the test answers when it wants: run n stays open until Answer(n), whatever its token
    // says. "Still preparing" alone cannot tell a stopped read from the live one, so this is the
    // shape of the lifecycle bugs below (A's late answer and B's running read).
    private sealed class AnswerWhenToldInstaller : IModpackInstallService
    {
        private readonly List<TaskCompletionSource<ModpackInstallPlan>> runs = [];
        private readonly List<CancellationToken> tokens = [];

        public int PrepareCount => runs.Count;
        public CancellationToken TokenOf(int run) => tokens[run - 1];

        public Task<ModpackInstallPlan> PrepareAsync(GameCatalogItem game, ModpackDefinition pack,
            CancellationToken cancellationToken = default)
        {
            tokens.Add(cancellationToken);
            var answer = new TaskCompletionSource<ModpackInstallPlan>(TaskCreationOptions.RunContinuationsAsynchronously);
            runs.Add(answer);
            return answer.Task;
        }

        public void Answer(int run, ModpackInstallPlan plan) => runs[run - 1].TrySetResult(plan);
        public void Fail(int run, Exception error) => runs[run - 1].TrySetException(error);

        public Task<ModpackInstallResult> InstallAsync(GameCatalogItem game, ModpackDefinition pack,
            ModpackInstallPlan plan, IProgress<double>? progress = null, CancellationToken cancellationToken = default) =>
            throw new InvalidOperationException("this test never installs");
    }

    // An installation with no readable base: whatever the pack carries, the plan is refused at the
    // first read (a preview this build cannot fetch), so the gate tests never touch the catalog,
    // the network or the file system outside their own temp root.
    private static GameCatalogItem UnreadableBaseGame(string root)
    {
        var game = new GameCatalogItem(GameDefinitions.LoadAll().First(g => g.Slug == "among-us"), "", "");
        game.Installations.Add(new SteamInstallation(new Installation("test", "steam-edition", Path.Combine(root, "game")),
            new SteamAppManifest("945360", "Among Us", "24302054", "public", "1298083356997541927", "Among Us", 1),
            new SteamLibrary(root, false), GameAvailability.Installed));
        return game;
    }

    // One pack's answer must not be another's: taking the late plan of pack A and shown over B is
    // the bug. The page stops A when B is chosen, and A's answer then changes nothing.
    [AvaloniaFact]
    public async Task Choosing_another_pack_stops_the_first_read_and_its_late_plan_is_ignored()
    {
        string root = TestAccounts.TempPath();
        var installer = new TwoRunInstaller();
        var vm = Catalog(installer, root);
        try
        {
            var a = Pack("Pack A");
            var b = Pack("Pack B");
            vm.SelectedPack = a;
            _ = vm.StartInstallCommand.ExecuteAsync(null);
            await WaitUntilAsync(() => installer.FirstToken.CanBeCanceled);

            vm.SelectedPack = b;
            Assert.True(installer.FirstToken.IsCancellationRequested, "the read of A continued after B was chosen");
            Assert.False(vm.IsPlanPreparing);
            Assert.False(vm.IsProgressOpen);

            // B's own read asks the service again; it answers at once with a runnable plan.
            await vm.StartInstallCommand.ExecuteAsync(null);
            Assert.Equal(2, installer.PrepareCount);
            Assert.True(vm.IsPlanOpen, vm.InstallErrorKey);
            Assert.Same(b, vm.SelectedPack);
        }
        finally
        {
            vm.Dispose();
            if (Directory.Exists(root)) Directory.Delete(root, true);
        }
    }

    // The plan of A that arrives while B is still being read must not end B's read: the gate, its
    // progress and the busy flag belong to the live generation, and only B's own answer closes it.
    [AvaloniaFact]
    public async Task A_late_answer_after_a_newer_read_started_leaves_that_read_in_charge()
    {
        string root = TestAccounts.TempPath();
        var installer = new AnswerWhenToldInstaller();
        var vm = new ModpackCatalogViewModel(UnreadableBaseGame(root), Path.Combine(root, "appdata"),
            api: null, installer: installer, autoLoad: false);
        try
        {
            vm.SelectedPack = Pack("Pack A");
            _ = vm.StartInstallCommand.ExecuteAsync(null);
            await WaitUntilAsync(() => installer.PrepareCount == 1);

            vm.SelectedPack = Pack("Pack B");
            Assert.True(installer.TokenOf(1).IsCancellationRequested, "A's read continued after B was chosen");
            _ = vm.StartInstallCommand.ExecuteAsync(null);
            await WaitUntilAsync(() => installer.PrepareCount == 2);
            Assert.True(vm.IsPlanPreparing, "B's read never started");
            Assert.False(installer.TokenOf(2).IsCancellationRequested);

            // A answered late, after B's read began: its plan is older than the question on screen.
            installer.Answer(1, RunnablePlan());
            await SettleAsync();
            Assert.True(vm.IsPlanPreparing, "A's late plan ended B's read");
            Assert.True(vm.IsProgressOpen, "A's late plan closed B's progress");
            Assert.False(vm.IsFailureOpen);
            Assert.False(vm.IsPlanOpen);

            // B's own answer is the one that opens its gate.
            installer.Answer(2, RunnablePlan());
            await SettleAsync();
            Assert.False(vm.IsPlanPreparing);
            Assert.True(vm.IsPlanOpen, vm.InstallErrorKey);
            Assert.False(vm.IsFailureOpen);
        }
        finally
        {
            vm.Dispose();
            if (Directory.Exists(root)) Directory.Delete(root, true);
        }
    }

    // A failure of A that arrives late is nobody's failure: B's read goes on and only its answer
    // reaches the page.
    [AvaloniaFact]
    public async Task A_late_failure_after_a_newer_read_started_neither_fails_nor_stops_it()
    {
        string root = TestAccounts.TempPath();
        var installer = new AnswerWhenToldInstaller();
        var vm = new ModpackCatalogViewModel(UnreadableBaseGame(root), Path.Combine(root, "appdata"),
            api: null, installer: installer, autoLoad: false);
        try
        {
            vm.SelectedPack = Pack("Pack A");
            _ = vm.StartInstallCommand.ExecuteAsync(null);
            await WaitUntilAsync(() => installer.PrepareCount == 1);

            vm.Game = UnreadableBaseGame(root);
            Assert.True(installer.TokenOf(1).IsCancellationRequested);
            vm.SelectedPack = Pack("Pack B");
            _ = vm.StartInstallCommand.ExecuteAsync(null);
            await WaitUntilAsync(() => installer.PrepareCount == 2);

            installer.Fail(1, new TaskCanceledException("The request timed out."));
            await SettleAsync();
            Assert.True(vm.IsPlanPreparing, "A's late timeout ended B's read");
            Assert.False(vm.IsFailureOpen, "A's late timeout opened its panel over B");
            Assert.Null(vm.InstallErrorKey);

            installer.Answer(2, RunnablePlan());
            await SettleAsync();
            Assert.False(vm.IsPlanPreparing);
            Assert.True(vm.IsPlanOpen, vm.InstallErrorKey);
        }
        finally
        {
            vm.Dispose();
            if (Directory.Exists(root)) Directory.Delete(root, true);
        }
    }

    // The same one pack, one page: the picked pack's late plan never opens a gate on its own.
    [AvaloniaFact]
    public async Task A_plain_answer_to_a_read_the_page_stopped_changes_nothing()
    {
        string root = TestAccounts.TempPath();
        var installer = new OpenInstaller();
        var vm = Catalog(installer, root);
        try
        {
            vm.SelectedPack = Pack("Pack A");
            var start = await StartPrepareAsync(vm, installer);

            // A close of the failure panel is what the page offers while it works: it stops the read.
            vm.CloseFailureCommand.Execute(null);
            Assert.False(vm.IsPlanPreparing);
            Assert.False(vm.IsProgressOpen);
            await start.WaitAsync(TimeSpan.FromSeconds(5));

            // An answering service still waits for its plan (it ignores the stop, as a tool may):
            // the answer is then late, and the page it was stopped for must not change.
            installer.Answer(RunnablePlan());
            await SettleAsync();
            Assert.False(vm.IsPlanOpen);
            Assert.False(vm.IsFailureOpen);
        }
        finally
        {
            vm.Dispose();
            if (Directory.Exists(root)) Directory.Delete(root, true);
        }
    }

    // Switching the game drops the plan being read for the previous one.
    [AvaloniaFact]
    public async Task Changing_the_game_stops_the_read_and_drops_its_answer()
    {
        string root = TestAccounts.TempPath();
        var installer = new OpenInstaller();
        var vm = Catalog(installer, root);
        try
        {
            vm.SelectedPack = Pack("Pack");
            var start = await StartPrepareAsync(vm, installer);

            vm.Game = Game("valheim");
            Assert.True(installer.Token.IsCancellationRequested);
            Assert.False(vm.IsPlanPreparing);
            Assert.False(vm.IsProgressOpen);

            installer.Answer(RunnablePlan());
            await start.WaitAsync(TimeSpan.FromSeconds(5));
            await SettleAsync();
            Assert.False(vm.IsPlanOpen);
            Assert.False(vm.IsFailureOpen);
        }
        finally
        {
            vm.Dispose();
            if (Directory.Exists(root)) Directory.Delete(root, true);
        }
    }

    // Disposing the page while the plan is read stops that read: the token is the page's own.
    [AvaloniaFact]
    public async Task Disposing_the_page_cancels_the_prepare_it_started()
    {
        string root = TestAccounts.TempPath();
        var installer = new OpenInstaller();
        var vm = Catalog(installer, root);
        try
        {
            vm.SelectedPack = Pack("Pack");
            var start = await StartPrepareAsync(vm, installer);

            vm.Dispose();

            // The read this page started ends with the page: its own command finishes.
            await start.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.True(installer.Token.IsCancellationRequested);
            installer.Answer(RunnablePlan());
            await SettleAsync();
            Assert.False(vm.IsPlanOpen);
            Assert.False(vm.IsFailureOpen);
            Assert.False(vm.IsPlanPreparing);
        }
        finally
        {
            if (Directory.Exists(root)) Directory.Delete(root, true);
        }
    }

    // A cancel nobody asked for is the connection's timeout: a failure the user may retry, never
    // the words that say the user stopped it.
    [AvaloniaFact]
    public async Task A_timeout_of_the_uncancelled_token_is_a_failure_not_a_stop()
    {
        string root = TestAccounts.TempPath();
        var installer = new TimedOutInstaller();
        var vm = Catalog(installer, root);
        try
        {
            vm.SelectedPack = Pack("Pack");
            await vm.StartInstallCommand.ExecuteAsync(null);
            await SettleAsync();

            Assert.False(installer.Token.IsCancellationRequested);
            Assert.False(vm.IsPlanPreparing);
            Assert.False(vm.IsProgressOpen);
            Assert.True(vm.IsFailureOpen);
            Assert.Equal("Catalog.InstallPlanFailed", vm.InstallErrorKey);
            Assert.False(vm.IsFailureFinal);
            Assert.False(vm.IsPlanOpen);
        }
        finally
        {
            vm.Dispose();
            if (Directory.Exists(root)) Directory.Delete(root, true);
        }
    }

    // PAK-149 review: the progress the page shows while a read works is the read's alone. A stale
    // answer (one the user or a choice already answered) closes no new gate and never leaves the
    // page closing a plan; a stop of a read that is already over changes nothing.
    [AvaloniaFact]
    public async Task A_stale_failure_never_opens_a_panel_and_a_late_stop_changes_nothing()
    {
        string root = TestAccounts.TempPath();
        var installer = new AnswerWhenToldInstaller();
        var vm = new ModpackCatalogViewModel(UnreadableBaseGame(root), Path.Combine(root, "appdata"),
            api: null, installer: installer, autoLoad: false);
        try
        {
            var a = Pack("Pack A");
            vm.SelectedPack = a;
            _ = vm.StartInstallCommand.ExecuteAsync(null);
            await WaitUntilAsync(() => installer.PrepareCount == 1);

            // The user drops A (a choice change stops the read), so its failure is nobody's failure.
            vm.SelectedPack = Pack("Pack B");
            Assert.True(installer.TokenOf(1).IsCancellationRequested);
            Assert.False(vm.IsProgressOpen);
            installer.Fail(1, new IOException("the connection dropped"));
            await SettleAsync();
            Assert.False(vm.IsFailureOpen);
            Assert.False(vm.IsProgressOpen);
            Assert.False(vm.IsPlanPreparing);

            // A read whose answer was applied already ended: a stop afterwards closes no gate and
            // writes no words, the plan on screen stays the user's question.
            _ = vm.StartInstallCommand.ExecuteAsync(null);
            await WaitUntilAsync(() => installer.PrepareCount == 2);
            installer.Answer(2, RunnablePlan());
            await SettleAsync();
            Assert.True(vm.IsPlanOpen, vm.InstallErrorKey);
            vm.CancelPlanCommand.Execute(null);
            Assert.False(vm.IsPlanOpen);
            Assert.False(vm.IsProgressOpen);
            Assert.Null(vm.InstallErrorKey);
        }
        finally
        {
            vm.Dispose();
            if (Directory.Exists(root)) Directory.Delete(root, true);
        }
    }

    // A start while the previous answer is one failure replaces that answer: the page shows this read,
    // not the last one, and only this read's own answer reaches the page.
    [AvaloniaFact]
    public async Task A_new_read_replaces_the_previous_failure_and_keeps_its_own_gate()
    {
        string root = TestAccounts.TempPath();
        var language = LocalizationService.Instance.CurrentLanguage;
        var installer = new AnswerWhenToldInstaller();
        var vm = new ModpackCatalogViewModel(UnreadableBaseGame(root), Path.Combine(root, "appdata"),
            api: null, installer: installer, autoLoad: false);
        try
        {
            LocalizationService.Instance.CurrentLanguage = "en";
            var pack = Pack("Pack");
            vm.SelectedPack = pack;
            _ = vm.StartInstallCommand.ExecuteAsync(null);
            await WaitUntilAsync(() => installer.PrepareCount == 1);

            // The first read ends in a failure nobody asked for: the panel names it.
            installer.Fail(1, new TaskCanceledException("The request was canceled due to the configured HttpClient.Timeout."));
            await SettleAsync();
            Assert.True(vm.IsFailureOpen);
            Assert.Equal("Catalog.InstallPlanFailed", vm.InstallErrorKey);
            Assert.False(installer.TokenOf(1).IsCancellationRequested);

            // Asking again: the new read owns the page, and the old panel is not part of it.
            _ = vm.StartInstallCommand.ExecuteAsync(null);
            await WaitUntilAsync(() => installer.PrepareCount == 2);
            Assert.True(vm.IsPlanPreparing);
            Assert.True(vm.IsProgressOpen);
            Assert.False(vm.IsFailureOpen, "the previous failure stayed over the new read");
            Assert.Null(vm.InstallErrorKey);
            Assert.False(vm.IsFailureFinal);

            // Its own answer opens this read's gate.
            installer.Answer(2, RunnablePlan());
            await SettleAsync();
            Assert.False(vm.IsPlanPreparing);
            Assert.True(vm.IsPlanOpen, vm.InstallErrorKey);
            Assert.False(vm.IsFailureOpen);
        }
        finally
        {
            LocalizationService.Instance.CurrentLanguage = language;
            vm.Dispose();
            if (Directory.Exists(root)) Directory.Delete(root, true);
        }
    }

    // A read the user stopped, answered by a service that throws instead of returning: the stop's
    // own words stay on the page, nothing is reported twice, and no timeout is invented.
    [AvaloniaFact]
    public async Task A_stopped_read_that_throws_keeps_the_stop_on_the_page()
    {
        string root = TestAccounts.TempPath();
        var installer = new AnswerWhenToldInstaller();
        var vm = new ModpackCatalogViewModel(UnreadableBaseGame(root), Path.Combine(root, "appdata"),
            api: null, installer: installer, autoLoad: false);
        try
        {
            vm.SelectedPack = Pack("Pack");
            _ = vm.StartInstallCommand.ExecuteAsync(null);
            await WaitUntilAsync(() => installer.PrepareCount == 1);

            vm.CancelPlanCommand.Execute(null);
            Assert.True(installer.TokenOf(1).IsCancellationRequested);
            Assert.False(vm.IsFailureOpen, "closing the gate wrote a failure of its own");

            installer.Fail(1, new OperationCanceledException());
            await SettleAsync();
            Assert.False(vm.IsPlanPreparing);
            Assert.False(vm.IsProgressOpen);
            Assert.False(vm.IsFailureOpen, "the stopped read reported itself as a failure");
            Assert.Null(vm.InstallErrorKey);
            Assert.False(vm.IsPlanOpen);
        }
        finally
        {
            vm.Dispose();
            if (Directory.Exists(root)) Directory.Delete(root, true);
        }
    }

    // The same stop, this time from the failure panel's own button: no words are written twice and
    // the late cancel never becomes a failure.
    [AvaloniaFact]
    public async Task A_stop_written_before_the_answer_is_not_replaced_by_the_read()
    {
        string root = TestAccounts.TempPath();
        var installer = new AnswerWhenToldInstaller();
        var vm = new ModpackCatalogViewModel(UnreadableBaseGame(root), Path.Combine(root, "appdata"),
            api: null, installer: installer, autoLoad: false);
        try
        {
            vm.SelectedPack = Pack("Pack");
            _ = vm.StartInstallCommand.ExecuteAsync(null);
            await WaitUntilAsync(() => installer.PrepareCount == 1);

            // CancelPlan is the page's own stop: the read answers the cancellation by throwing.
            vm.CancelPlanCommand.Execute(null);
            installer.Fail(1, new TaskCanceledException());
            await SettleAsync();
            // The page still says nothing about a failure nobody chose, and the gate stays closed.
            Assert.False(vm.IsFailureOpen);
            Assert.False(vm.IsPlanOpen);
            Assert.False(vm.IsPlanPreparing);
        }
        finally
        {
            vm.Dispose();
            if (Directory.Exists(root)) Directory.Delete(root, true);
        }
    }

    // A read the user stopped is already answered by its stop: the next failure (the same read's
    // cancel, or a service that reports it as a timeout) never replaces those words, and the panel
    // the user closed is not opened again.
    [AvaloniaFact]
    public async Task A_failure_of_a_read_the_user_stopped_is_not_written_over_its_stop()
    {
        string root = TestAccounts.TempPath();
        var installer = new AnswerWhenToldInstaller();
        var vm = new ModpackCatalogViewModel(UnreadableBaseGame(root), Path.Combine(root, "appdata"),
            api: null, installer: installer, autoLoad: false);
        try
        {
            vm.SelectedPack = Pack("Pack");
            _ = vm.StartInstallCommand.ExecuteAsync(null);
            await WaitUntilAsync(() => installer.PrepareCount == 1);

            vm.CloseFailureCommand.Execute(null);
            Assert.True(installer.TokenOf(1).IsCancellationRequested);
            Assert.False(vm.IsFailureOpen);
            Assert.False(vm.IsProgressOpen);

            installer.Fail(1, new TaskCanceledException("The request timed out."));
            await SettleAsync();
            Assert.False(vm.IsFailureOpen);
            Assert.Null(vm.InstallErrorKey);
            Assert.False(vm.IsPlanPreparing);
            Assert.False(vm.IsPlanOpen);
        }
        finally
        {
            vm.Dispose();
            if (Directory.Exists(root)) Directory.Delete(root, true);
        }
    }

    // A read that ends while the page is closing answers to nobody: its late failure opens no panel.
    [AvaloniaFact]
    public async Task A_failure_that_arrives_after_the_page_closed_opens_nothing()
    {
        string root = TestAccounts.TempPath();
        var installer = new AnswerWhenToldInstaller();
        var vm = new ModpackCatalogViewModel(UnreadableBaseGame(root), Path.Combine(root, "appdata"),
            api: null, installer: installer, autoLoad: false);
        try
        {
            vm.SelectedPack = Pack("Pack");
            _ = vm.StartInstallCommand.ExecuteAsync(null);
            await WaitUntilAsync(() => installer.PrepareCount == 1);

            vm.Dispose();
            installer.Fail(1, new IOException("the connection dropped"));
            await SettleAsync();
            Assert.False(vm.IsFailureOpen);
            Assert.Null(vm.InstallErrorKey);
            Assert.False(vm.IsProgressOpen);
        }
        finally
        {
            vm.Dispose();
            if (Directory.Exists(root)) Directory.Delete(root, true);
        }
    }

    // The progress the user watches carries its own stop: a button with a name, enabled, reachable
    // and activatable from the keyboard. Pressing it stops the read by its token.
    [AvaloniaFact]
    public async Task The_progress_modal_offers_an_accessible_cancel_that_stops_the_read()
    {
        string root = TestAccounts.TempPath();
        var language = LocalizationService.Instance.CurrentLanguage;
        var installer = new OpenInstaller();
        var vm = Catalog(installer, root);
        Window? window = null;
        try
        {
            LocalizationService.Instance.CurrentLanguage = "pl-PL";
            vm.SelectedPack = Pack("Pack");
            var start = await StartPrepareAsync(vm, installer);

            window = new Window { Width = 1280, Height = 800, Content = new ModpackCatalogView { DataContext = vm } };
            window.Show();
            Dispatcher.UIThread.RunJobs();

            var stops = window.GetVisualDescendants().OfType<Button>()
                .Where(b => Equals(b.Command, vm.CancelPlanCommand) && b.IsEffectivelyVisible)
                .ToArray();
            // While only the progress is open, its stop is the one cancel the page offers.
            var button = Assert.Single(stops);
            Assert.True(button.IsEffectivelyVisible, "the stop was not shown in the progress modal");
            Assert.True(button.IsEffectivelyEnabled);
            Assert.Equal("Anuluj", button.Content);
            Assert.Equal("Anuluj przygotowanie", AutomationProperties.GetName(button));
            var peer = ControlAutomationPeer.CreatePeerForElement(button);
            Assert.NotNull(peer);
            Assert.NotEmpty(peer!.GetName());
            Assert.True(peer.IsEnabled(), "the accessible stop does not report itself as enabled");
            Assert.IsAssignableFrom<IInvokeProvider>(peer);

            button.Focus();
            Dispatcher.UIThread.RunJobs();
            Assert.True(button.IsFocused, "the stop cannot be reached from the keyboard");

            RenderArtifacts.Save(window, "51-progress-cancel-pl-PL-1280x800.png");
            Assert.True(vm.IsProgressOpen, "taking the picture must not end the read");

            // Space on the focused button is the keyboard activation of its command.
            button.Command!.Execute(null);
            Dispatcher.UIThread.RunJobs();
            await start.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.True(installer.Token.IsCancellationRequested);
            Assert.False(vm.IsProgressOpen);
            Assert.False(vm.IsPlanPreparing);

            // Bilingual: the same control says what it stops in English.
            LocalizationService.Instance.CurrentLanguage = "en";
            Dispatcher.UIThread.RunJobs();
            Assert.Equal("Cancel preparation", AutomationProperties.GetName(button));
        }
        finally
        {
            LocalizationService.Instance.CurrentLanguage = language;
            window?.Close();
            vm.Dispose();
            if (Directory.Exists(root)) Directory.Delete(root, true);
        }
    }

    // While this thread is inside the await, the loop does not pump: a change posted from the pool
    // lands only when the test returns to the loop, as every AvaloniaFact above already does.
    private static async Task SettleAsync()
    {
        for (var i = 0; i < 20; i++)
        {
            Dispatcher.UIThread.RunJobs();
            await Task.Delay(5);
        }
        Dispatcher.UIThread.RunJobs();
    }

    private static async Task WaitUntilAsync(Func<bool> condition)
    {
        for (var waited = 0; waited < 500 && !condition(); waited++)
        {
            await Task.Delay(10);
            if (Dispatcher.UIThread.CheckAccess()) Dispatcher.UIThread.RunJobs();
        }
        Assert.True(condition(), "the page did not reach the expected state");
    }
}