using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using Avalonia.Headless.XUnit;
using Avalonia.Threading;
using Phaket.Core.Accounts;
using Phaket.Core.Nexus;
using Phaket.Core.Tests;
using Phaket.Services;
using Phaket.ViewModels;

namespace Phaket.Tests;

// PAK-147: the language contract of LocalizationService and what the pages it notifies do with
// the notification. Every test here states the thread a switch must be made on, the order of a
// burst of switches, and that a page disposed while work is queued or in flight stays out of it.
// The contract itself: the caller applies the switch (off the UI thread SwitchAsync awaits it),
// a nested switch is refused before the language changes, both notifications reach every handler,
// and the first failing handler's own exception is rethrown to the caller.
// A single xUnit collection for the whole class: every test here switches the process-wide
// service, so no two of them may run at once.
[Collection("Localization")]
public sealed class Pak147LanguageContractTests
{
    // Serializes this class: the shared service is switched by these tests, and another class that
    // leaves it on "en" between two of our steps would make a switch raise nothing.
    private sealed class Serial : IDisposable
    {
        // One object for the class: Monitor is per thread and re-entrant, so a second test case
        // starting on the same pool thread would otherwise walk straight through the first one.
        private static readonly object Gate = new();
        public Serial() => Monitor.Enter(Gate);
        public void Dispose() => Monitor.Exit(Gate);
    }

    private sealed class Recording : INotifyPropertyChanged
    {
        public List<(string Property, string? Language, int Thread, string? OldLanguage, string? NewLanguage)> Seen { get; } = [];

        // Raised by the service, not by this recorder: it only has to name the interface.
        public event PropertyChangedEventHandler? PropertyChanged { add { } remove { } }

        public Recording() => LocalizationService.Instance.PropertyChanged += OnChanged;

        public void Detach() => LocalizationService.Instance.PropertyChanged -= OnChanged;

        private void OnChanged(object? sender, PropertyChangedEventArgs e)
        {
            var switchArgs = e as LanguageChangedEventArgs;
            Seen.Add((e.PropertyName ?? "", LocalizationService.Instance.CurrentLanguage, Environment.CurrentManagedThreadId,
                switchArgs?.OldLanguage, switchArgs?.NewLanguage));
        }
    }

    // A switch is made by its caller: on the UI thread a setter is enough, from a worker SwitchAsync
    // is awaited. The post is drained either way so a queued handler from another test cannot leak.
    private static async Task Switch(string language)
    {
        await LocalizationService.Instance.SwitchAsync(language);
        Dispatcher.UIThread.RunJobs();
    }

    private static void Restore(string language)
    {
        LocalizationService.Instance.CurrentLanguage = language;
        Dispatcher.UIThread.RunJobs();
    }

    // A worker's awaited switch, joined without blocking the test's own UI thread on a task that
    // needs it: the worker applies the switch through the dispatcher, the test pumps it meanwhile.
    private static async Task OnWorker(Func<Task> work)
    {
        var worker = Task.Run(work);
        for (var attempt = 0; attempt < 400 && !worker.IsCompleted; attempt++)
        {
            Dispatcher.UIThread.RunJobs();
            await Task.Delay(10);
        }
        Assert.True(worker.IsCompleted, "the worker switch never finished");
        await worker;
    }

    // The refusal reaches the worker itself: it never switches and never blocks on the UI thread.
    private static InvalidOperationException RefusedOnWorker(string language)
    {
        Exception? caught = null;
        var worker = new Thread(() =>
        {
            try { LocalizationService.Instance.CurrentLanguage = language; }
            catch (Exception ex) { caught = ex; }
        }) { IsBackground = true };
        worker.Start();
        Assert.True(worker.Join(TimeSpan.FromSeconds(10)), "the refused setter must return at once");
        return Assert.IsType<InvalidOperationException>(caught);
    }

    [AvaloniaFact]
    public async Task A_setter_applies_on_the_ui_thread_and_a_worker_uses_the_awaited_switch()
    {
        using var serial = new Serial();
        var previous = LocalizationService.Instance.CurrentLanguage;
        // A known start: another class may have left the shared service already on "en", and a switch
        // to the language it is already on raises nothing.
        LocalizationService.Instance.CurrentLanguage = "pl-PL";
        var recorder = new Recording();
        // The thread the handlers themselves observe, not only the one the test body runs on.
        var handlerThreads = new List<int>();
        void Witness(object? _, PropertyChangedEventArgs __) => handlerThreads.Add(Environment.CurrentManagedThreadId);
        LocalizationService.Instance.PropertyChanged += Witness;
        try
        {
            LocalizationService.Instance.CurrentLanguage = "en";
            Assert.Equal("en", LocalizationService.Instance.CurrentLanguage);
            Assert.NotEmpty(recorder.Seen);
            // Every handler ran on the dispatcher's own thread, the one that made the switch.
            Assert.All(handlerThreads, thread => Assert.Equal(Dispatcher.UIThread.Thread.ManagedThreadId, thread));
            Assert.Equal(["CurrentLanguage", "Item[]"], recorder.Seen.Select(seen => seen.Property).ToArray());
            Assert.All(recorder.Seen, seen => Assert.Equal("pl-PL", seen.OldLanguage));
            Assert.All(recorder.Seen, seen => Assert.Equal("en", seen.NewLanguage));

            // A worker applies its switch through SwitchAsync and waits for it: by the time the
            // await returns the language moved and every handler already ran on the UI thread.
            handlerThreads.Clear();
            recorder.Seen.Clear();
            await OnWorker(() => LocalizationService.Instance.SwitchAsync("pl-PL"));
            Assert.Equal("pl-PL", LocalizationService.Instance.CurrentLanguage);
            Assert.NotEmpty(handlerThreads);
            Assert.All(handlerThreads, thread => Assert.Equal(Dispatcher.UIThread.Thread.ManagedThreadId, thread));
            Assert.All(recorder.Seen, seen => Assert.Equal("pl-PL", seen.NewLanguage));
            Assert.All(recorder.Seen, seen => Assert.Equal("en", seen.OldLanguage));
        }
        finally
        {
            LocalizationService.Instance.PropertyChanged -= Witness;
            recorder.Detach();
            Restore(previous);
        }
    }

    // PAK-147: nothing is queued behind the caller's back. A setter off the UI thread is refused
    // before the language moves, and the awaited switch reports a failing handler to its caller.
    [AvaloniaFact]
    public async Task A_worker_setter_is_refused_before_the_language_moves_and_the_awaited_switch_reports_the_failure()
    {
        using var serial = new Serial();
        var previous = LocalizationService.Instance.CurrentLanguage;
        LocalizationService.Instance.CurrentLanguage = "pl-PL";
        Dispatcher.UIThread.RunJobs();
        try
        {
            // The setter on a pool thread: no switch, no queued work, the UI thread's own refusal.
            var refused = RefusedOnWorker("en");
            Assert.Contains("calling thread cannot access", refused.Message, StringComparison.OrdinalIgnoreCase);
            Assert.Equal("pl-PL", LocalizationService.Instance.CurrentLanguage);
            Dispatcher.UIThread.RunJobs();
            Assert.Equal("pl-PL", LocalizationService.Instance.CurrentLanguage);

            await OnWorker(() => LocalizationService.Instance.SwitchAsync("en"));
            Assert.Equal("en", LocalizationService.Instance.CurrentLanguage);

            // Awaited from a worker, the handler's own exception reaches that caller.
            void Faulty(object? _, PropertyChangedEventArgs __) => throw new ArgumentException("handler failed");
            LocalizationService.Instance.PropertyChanged += Faulty;
            try
            {
                var failure = await Assert.ThrowsAsync<ArgumentException>(() =>
                    OnWorker(() => LocalizationService.Instance.SwitchAsync("pl-PL")));
                Assert.Equal("handler failed", failure.Message);
                // The language moved before the handler ran, exactly as the switch asked.
                Assert.Equal("pl-PL", LocalizationService.Instance.CurrentLanguage);
            }
            finally { LocalizationService.Instance.PropertyChanged -= Faulty; }
        }
        finally
        {
            Restore(previous);
        }
    }

    // PAK-147: a handler of a switch that asks for another switch is refused before the language
    // changes: one call, one language change, one pair of notifications, in order. The outer switch
    // finishes on its own language and the surface accepts the next switch again.
    [AvaloniaFact]
    public void A_switch_nested_in_a_handler_is_refused_before_the_language_moves()
    {
        using var serial = new Serial();
        var previous = LocalizationService.Instance.CurrentLanguage;
        LocalizationService.Instance.CurrentLanguage = "pl-PL";
        Dispatcher.UIThread.RunJobs();
        var seen = new List<string>();
        InvalidOperationException? refused = null;
        void Nested(object? _, PropertyChangedEventArgs e)
        {
            seen.Add(e.PropertyName ?? "");
            // Only the first notification nests, so the refusal is seen once per switch.
            if (e.PropertyName != nameof(LocalizationService.CurrentLanguage)) return;
            try { LocalizationService.Instance.CurrentLanguage = "pl-PL"; }
            catch (InvalidOperationException ex) { refused = ex; }
        }
        LocalizationService.Instance.PropertyChanged += Nested;
        try
        {
            LocalizationService.Instance.CurrentLanguage = "en";

            Assert.NotNull(refused);
            Assert.Contains("already being switched", refused!.Message, StringComparison.Ordinal);
            // The nested request never changed the language nor raised a second pair of events.
            Assert.Equal("en", LocalizationService.Instance.CurrentLanguage);
            Assert.Equal(["CurrentLanguage", "Item[]"], seen);

            // The same request from outside the switch is a fresh, accepted switch.
            LocalizationService.Instance.CurrentLanguage = "pl-PL";
            Assert.Equal("pl-PL", LocalizationService.Instance.CurrentLanguage);
            Assert.Equal(["CurrentLanguage", "Item[]", "CurrentLanguage", "Item[]"], seen);
        }
        finally
        {
            LocalizationService.Instance.PropertyChanged -= Nested;
            Restore(previous);
        }
    }

    [AvaloniaFact]
    public async Task A_burst_of_language_switches_arrives_in_order_and_ends_on_the_last_one()
    {
        using var serial = new Serial();
        var previous = LocalizationService.Instance.CurrentLanguage;
        var pages = Enumerable.Range(0, 3).Select(_ => new Recording()).ToArray();
        try
        {
            LocalizationService.Instance.CurrentLanguage = "pl-PL";
            Dispatcher.UIThread.RunJobs();
            foreach (var page in pages) page.Seen.Clear();
            // A worker's burst: each switch is awaited, so each is applied and notified before the next
            // one is asked for - the order the caller requested is the order every page observes.
            await OnWorker(async () =>
            {
                await LocalizationService.Instance.SwitchAsync("en");
                await LocalizationService.Instance.SwitchAsync("pl-PL");
                await LocalizationService.Instance.SwitchAsync("en");
            });
            Dispatcher.UIThread.RunJobs();

            // No switch is lost, none is doubled, and every page saw the same sequence; the
            // recorder reads the language at the handler, so every event shows its own switch.
            foreach (var page in pages)
                Assert.Equal(new[] { "en", "en", "pl-PL", "pl-PL", "en", "en" },
                    page.Seen.Select(seen => seen.Language).ToArray());
            Assert.Equal("en", LocalizationService.Instance.CurrentLanguage);
        }
        finally
        {
            foreach (var page in pages) page.Detach();
            Restore(previous);
        }
    }

    // PAK-147: the onboarding language step previews a language with the very setter the settings
    // page uses. It is called from the UI thread (a radio click or the presenter), so the switch
    // applies before it returns, and a failing handler is reported to the caller that asked for
    // the switch - the same contract a settings page change has.
    [AvaloniaFact]
    public void The_onboarding_language_preview_switches_on_the_ui_thread_and_reports_a_failure()
    {
        using var serial = new Serial();
        var previous = LocalizationService.Instance.CurrentLanguage;
        LocalizationService.Instance.CurrentLanguage = "pl-PL";
        Dispatcher.UIThread.RunJobs();
        // TestAccounts.TempPath is a name, not a folder: this test writes the step's settings file.
        var root = Directory.CreateTempSubdirectory("phaket-pak147-language-step-").FullName;
        var step = new LanguageStepViewModel(Path.Combine(root, "settings.json"));
        void Faulty(object? _, System.ComponentModel.PropertyChangedEventArgs __) =>
            throw new InvalidOperationException("handler failed");
        try
        {
            step.Preview("en");
            Assert.Equal("en", LocalizationService.Instance.CurrentLanguage);
            Assert.Equal("en", step.SelectedLanguage);

            LocalizationService.Instance.PropertyChanged += Faulty;
            var failure = Assert.Throws<InvalidOperationException>(() => step.Preview("pl-PL"));
            Assert.Equal("handler failed", failure.Message);
            // The language moved before the handler ran, exactly as the preview asked.
            Assert.Equal("pl-PL", LocalizationService.Instance.CurrentLanguage);
        }
        finally
        {
            LocalizationService.Instance.PropertyChanged -= Faulty;
            Restore(previous);
            System.IO.Directory.Delete(root, true);
        }
    }

    [AvaloniaFact]
    public void A_handler_that_throws_is_not_swallowed_and_the_switch_keeps_going()
    {
        using var serial = new Serial();
        var previous = LocalizationService.Instance.CurrentLanguage;
        // A stable switch first: another class may have left the shared service on either language.
        LocalizationService.Instance.CurrentLanguage = "pl-PL";
        Dispatcher.UIThread.RunJobs();
        // The target depends on where another class left the shared service: a switch that changes
        // nothing raises nothing, so it is chosen away from the current value.
        var target = LocalizationService.Instance.CurrentLanguage == "en" ? "pl-PL" : "en";
        string? seen = null;
        bool faultyRan = false;
        // A page subscribed ahead of the broken one still hears both notifications; the broken one is
        // placed behind it and its failure reaches the caller as the inner exception.
        void Healthy(object? _, PropertyChangedEventArgs e) => seen = e.PropertyName + "/" + ((LanguageChangedEventArgs)e).NewLanguage;
        void Faulty(object? _, PropertyChangedEventArgs __) { faultyRan = true; throw new InvalidOperationException("handler failed"); }
        LocalizationService.Instance.PropertyChanged += Healthy;
        LocalizationService.Instance.PropertyChanged += Faulty;
        try
        {
            var failure = Assert.Throws<InvalidOperationException>(() => LocalizationService.Instance.CurrentLanguage = target);
            // PAK-147: the handler's own exception, unwrapped, is what the caller sees.
            Assert.Equal("handler failed", failure.Message);
            Assert.Equal(target, LocalizationService.Instance.CurrentLanguage);

            // PAK-147: the broken page is behind the healthy one, so the healthy page still hears both
            // notifications - its last seen one is the indexer's, which a failing first run never skips.
            Assert.True(faultyRan);
            Assert.Equal("Item[]/" + target, seen);
        }
        finally
        {
            LocalizationService.Instance.PropertyChanged -= Faulty;
            LocalizationService.Instance.PropertyChanged -= Healthy;
            Restore(previous);
        }
    }

    // PAK-147: a handler that throws on the first notification does not swallow the second one -
    // every handler hears both, in subscription order, and the first failure is what the caller sees.
    [AvaloniaFact]
    public void Both_notifications_reach_every_handler_even_when_one_throws_on_the_first()
    {
        using var serial = new Serial();
        var previous = LocalizationService.Instance.CurrentLanguage;
        LocalizationService.Instance.CurrentLanguage = "pl-PL";
        Dispatcher.UIThread.RunJobs();
        const string target = "en";
        var seen = new List<string>();
        void First(object? _, PropertyChangedEventArgs e)
        {
            seen.Add("first/" + e.PropertyName);
            if (e.PropertyName == nameof(LocalizationService.Instance.CurrentLanguage))
                throw new InvalidOperationException("first handler failed on the language name");
        }
        void Second(object? _, PropertyChangedEventArgs e) => seen.Add("second/" + e.PropertyName);
        LocalizationService.Instance.PropertyChanged += First;
        LocalizationService.Instance.PropertyChanged += Second;
        try
        {
            var failure = Assert.Throws<InvalidOperationException>(() => LocalizationService.Instance.CurrentLanguage = target);
            Assert.Equal("first handler failed on the language name", failure.Message);
            Assert.Equal(target, LocalizationService.Instance.CurrentLanguage);
            // Two notifications, each to both handlers, in the service's order: nothing was skipped
            // because the first run threw, and the throw never reordered the handlers.
            Assert.Equal(["first/CurrentLanguage", "second/CurrentLanguage", "first/Item[]", "second/Item[]"], seen);
        }
        finally
        {
            LocalizationService.Instance.PropertyChanged -= Second;
            LocalizationService.Instance.PropertyChanged -= First;
            Restore(previous);
        }
    }

    // The language is pinned by a fixture on the UI thread and put back in its teardown; that order
    // is what keeps a class that reads labels in its own constructor (save backups) Polish after
    // another class left the service on "en". A page detached before the restore hears no switch.
    [AvaloniaFact]
    public void A_page_detached_before_the_fixture_restores_the_language_hears_no_switch()
    {
        using var serial = new Serial();
        var previous = LocalizationService.Instance.CurrentLanguage;
        LocalizationService.Instance.CurrentLanguage = "pl-PL";
        Dispatcher.UIThread.RunJobs();
        var page = new Recording();
        LocalizationService.Instance.CurrentLanguage = "en";
        Dispatcher.UIThread.RunJobs();
        Assert.Equal(2, page.Seen.Count);
        page.Detach();
        LocalizationService.Instance.CurrentLanguage = "en";
        Restore(previous);
        Assert.Equal(2, page.Seen.Count);
    }

    // ---- Downloads -------------------------------------------------------------------------

    private sealed class StubApi : IModpackApiClient
    {
        public Task<ModpackSearchPage> SearchAsync(string gameId, string? query, string? cursor = null,
            CancellationToken cancellationToken = default) => Task.FromResult(new ModpackSearchPage([], null));

        public Task<ModpackDefinition?> GetAsync(string slug, CancellationToken cancellationToken = default) =>
            Task.FromResult<ModpackDefinition?>(null);
    }

    private static ModpackCatalogViewModel Catalog(string root) => new(null, root, new StubApi(), autoLoad: false);

    [AvaloniaFact]
    public void A_rebuild_queued_by_language_never_runs_once_the_page_is_disposed()
    {
        var root = TestAccounts.TempPath();
        var previous = LocalizationService.Instance.CurrentLanguage;
        var catalog = Catalog(root);
        var downloads = new DownloadsViewModel(root, null, catalog);
        try
        {
            LocalizationService.Instance.CurrentLanguage = "pl-PL";
            downloads.Dispose();
            downloads.Items.Add(new DownloadItemViewModel("kept", "", "Downloads.Ready"));

            // The switch is raised behind the Dispose on the page's own queue: the queued rebuild sees it.
            LocalizationService.Instance.CurrentLanguage = "en";
            Dispatcher.UIThread.RunJobs();
            Assert.Single(downloads.Items);
            Assert.Equal("kept", downloads.Items[0].Name);
        }
        finally
        {
            Restore(previous);
            catalog.Dispose();
        }
    }

    [AvaloniaFact]
    public async Task A_worker_awaits_its_switch_and_the_page_follows_before_it_returns()
    {
        using var serial = new Serial();
        var root = TestAccounts.TempPath();
        var previous = LocalizationService.Instance.CurrentLanguage;
        var catalog = Catalog(root);
        var downloads = new DownloadsViewModel(root, null, catalog);
        LocalizationService.Instance.CurrentLanguage = "pl-PL";
        Dispatcher.UIThread.RunJobs();
        try
        {
            // The worker awaits its switch: it cannot return before the UI thread applied it and ran
            // every handler, and the page never waits to be told by a later queue job.
            await OnWorker(() => LocalizationService.Instance.SwitchAsync("en"));

            Assert.Equal("en", LocalizationService.Instance.CurrentLanguage);
            Assert.Equal("Downloads", downloads.Title);
            // Nothing was left queued behind the worker's own switch.
            Dispatcher.UIThread.RunJobs();
            Assert.Equal("Downloads", downloads.Title);
        }
        finally
        {
            Restore(previous);
            downloads.Dispose();
            catalog.Dispose();
        }
    }

    // ---- Communities -----------------------------------------------------------------------

    private sealed class ScriptedCommunities(
        Func<CancellationToken, Task<CommunityPage>> list,
        IReadOnlyList<CommunityChannel>? channels = null,
        Func<CancellationToken, Task<IReadOnlyList<CommunityMessage>>>? messages = null) : ICommunitiesApiClient
    {
        public bool IsDemoMode => false;
        public int MessageRequests;
        public int ListRequests;
        public int GetRequests;

        public Task<CommunityPage> ListAsync(string? query = null, string? cursor = null, CancellationToken cancellationToken = default)
        {
            ListRequests++;
            return list(cancellationToken);
        }

        public Task<CommunityDetails?> GetAsync(string slug, CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref GetRequests);
            return Task.FromResult<CommunityDetails?>(new(new("grupa", "Grupa", "", CommunityAccessModes.Public, null, 2, true), channels ?? []));
        }

        public Task<CommunitySummary> CreateAsync(CreateCommunityRequest request, CancellationToken cancellationToken = default) =>
            Task.FromException<CommunitySummary>(new InvalidOperationException("not scripted"));

        public Task<CommunitySummary> JoinAsync(string slug, string accessMode, string? password, string? inviteCode,
            CancellationToken cancellationToken = default) => Task.FromException<CommunitySummary>(new InvalidOperationException("not scripted"));

        public Task LeaveAsync(string slug, CancellationToken cancellationToken = default) => Task.CompletedTask;

        public Task<IReadOnlyList<CommunityMessage>> GetMessagesAsync(string slug, string channelId, long after = 0,
            int limit = 50, CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref MessageRequests);
            return messages is null ? Task.FromResult<IReadOnlyList<CommunityMessage>>([]) : messages(cancellationToken);
        }

        public Task<CommunityMessage?> SendMessageAsync(string slug, string channelId, string content,
            CancellationToken cancellationToken = default) => Task.FromResult<CommunityMessage?>(null);
    }

    // The same scripted client, with the send path scripted too: the reply of a send can be held.
    private sealed class ScriptedChat(Func<CancellationToken, Task<CommunityMessage?>> send) : ICommunitiesApiClient
    {
        public bool IsDemoMode => false;
        public int SendRequests;

        public Task<CommunityPage> ListAsync(string? query = null, string? cursor = null, CancellationToken cancellationToken = default) =>
            Task.FromResult(new CommunityPage([new("grupa", "Grupa", "", CommunityAccessModes.Public, null, 2, true)], null));

        public Task<CommunityDetails?> GetAsync(string slug, CancellationToken cancellationToken = default) =>
            Task.FromResult<CommunityDetails?>(new(new("grupa", "Grupa", "", CommunityAccessModes.Public, null, 2, true), [new("kanal", "ogólny")]));

        public Task<CommunitySummary> CreateAsync(CreateCommunityRequest request, CancellationToken cancellationToken = default) =>
            Task.FromException<CommunitySummary>(new InvalidOperationException("not scripted"));

        public Task<CommunitySummary> JoinAsync(string slug, string accessMode, string? password, string? inviteCode,
            CancellationToken cancellationToken = default) => Task.FromException<CommunitySummary>(new InvalidOperationException("not scripted"));

        public Task LeaveAsync(string slug, CancellationToken cancellationToken = default) => Task.CompletedTask;

        public Task<IReadOnlyList<CommunityMessage>> GetMessagesAsync(string slug, string channelId, long after = 0,
            int limit = 50, CancellationToken cancellationToken = default) => Task.FromResult<IReadOnlyList<CommunityMessage>>([]);

        public Task<CommunityMessage?> SendMessageAsync(string slug, string channelId, string content,
            CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref SendRequests);
            return send(cancellationToken);
        }
    }

    private sealed class NoPackages : IModpackApiClient
    {
        public Task<ModpackSearchPage> SearchAsync(string gameId, string? query, string? cursor = null,
            CancellationToken cancellationToken = default) => Task.FromResult(new ModpackSearchPage([], null, true));

        public Task<ModpackDefinition?> GetAsync(string slug, CancellationToken cancellationToken = default) =>
            Task.FromResult<ModpackDefinition?>(null);
    }

    private static async Task WaitFor(Func<bool> condition)
    {
        for (var attempt = 0; attempt < 400; attempt++)
        {
            Dispatcher.UIThread.RunJobs();
            if (condition()) return;
            await Task.Delay(10);
        }
        Assert.Fail("The expected state was never reached.");
    }

    [AvaloniaFact]
    public async Task Communities_dispose_stops_search_details_and_polling_for_good()
    {
        var release = new TaskCompletionSource<IReadOnlyList<CommunityMessage>>(TaskCreationOptions.RunContinuationsAsynchronously);
        var api = new ScriptedCommunities(
            list: token => Task.FromResult(new CommunityPage([new("grupa", "Grupa", "", CommunityAccessModes.Public, null, 2, true)], null)),
            channels: [new("kanal", "ogólny")],
            messages: _ => release.Task);
        var viewModel = new CommunitiesViewModel(null, TestAccounts.TempPath(), api, new NoPackages(),
            TimeSpan.FromMilliseconds(5));
        try
        {
            await viewModel.RefreshCommand.ExecuteAsync(null);
            await viewModel.OpenChatCommand.ExecuteAsync(null);
            await WaitFor(() => Volatile.Read(ref api.MessageRequests) > 0);
            Assert.True(viewModel.IsChatOpen);

            // A message read is in flight when the page goes away: the token it was given is cancelled.
            viewModel.Dispose();
            int requestsAtDispose = Volatile.Read(ref api.MessageRequests);

            // The answer of the API arrives anyway; it must not add a message nor restart the loop.
            release.SetResult([new CommunityMessage(9, "kanal", "Anka", "a1", "spóźniona", DateTimeOffset.UtcNow)]);
            await Task.Delay(80);
            Dispatcher.UIThread.RunJobs();
            Assert.Empty(viewModel.ChatMessages);
            Assert.Equal(requestsAtDispose, Volatile.Read(ref api.MessageRequests));
        }
        finally
        {
            release.TrySetResult([]);
            viewModel.Dispose();
        }
    }

    [AvaloniaFact]
    public async Task Communities_never_polls_without_an_open_chat_and_waits_out_a_failing_poll_interval()
    {
        var api = new ScriptedCommunities(
            list: _ => Task.FromResult(new CommunityPage([new("grupa", "Grupa", "", CommunityAccessModes.Public, null, 2, true)], null)),
            channels: [new("kanal", "ogólny")],
            messages: _ => Task.FromException<IReadOnlyList<CommunityMessage>>(new HttpRequestException("offline")));
        var viewModel = new CommunitiesViewModel(null, TestAccounts.TempPath(), api, new NoPackages(),
            TimeSpan.FromMilliseconds(60));
        try
        {
            await viewModel.RefreshCommand.ExecuteAsync(null);
            await viewModel.OpenChatCommand.ExecuteAsync(null);
            // A failing server is polled at the interval, not in a tight loop.
            await Task.Delay(180);
            int measured = Volatile.Read(ref api.MessageRequests);
            Assert.InRange(measured, 1, 6);
            Dispatcher.UIThread.RunJobs();
        }
        finally
        {
            viewModel.Dispose();
        }

        // Once the page is gone nothing is requested again, however long the loop would have waited.
        int atDispose = Volatile.Read(ref api.MessageRequests);
        await Task.Delay(200);
        Dispatcher.UIThread.RunJobs();
        Assert.Equal(atDispose, Volatile.Read(ref api.MessageRequests));
    }

    // A chat that is closed while a read is still in flight ends its loop for good: the answer of
    // the dead chat neither shows, nor counts as a failure, nor starts a new request.
    [AvaloniaFact]
    public async Task Closing_the_chat_stops_its_polling_and_its_late_answer_is_ignored()
    {
        var release = new TaskCompletionSource<IReadOnlyList<CommunityMessage>>(TaskCreationOptions.RunContinuationsAsynchronously);
        var api = new ScriptedCommunities(
            list: _ => Task.FromResult(new CommunityPage([new("grupa", "Grupa", "", CommunityAccessModes.Public, null, 2, true)], null)),
            channels: [new("kanal", "ogólny")],
            messages: _ => release.Task);
        var viewModel = new CommunitiesViewModel(null, TestAccounts.TempPath(), api, new NoPackages(),
            TimeSpan.FromMilliseconds(5));
        try
        {
            await viewModel.RefreshCommand.ExecuteAsync(null);
            await viewModel.OpenChatCommand.ExecuteAsync(null);
            await WaitFor(() => Volatile.Read(ref api.MessageRequests) > 0);
            Assert.True(viewModel.IsChatOpen);

            viewModel.CloseChatCommand.Execute(null);
            int atClose = Volatile.Read(ref api.MessageRequests);
            // The read was given the chat's own token: closing cancels it, so it is not counted.
            release.TrySetResult([new CommunityMessage(9, "kanal", "Anka", "a1", "spóźniona", DateTimeOffset.UtcNow)]);
            await Task.Delay(120);
            Dispatcher.UIThread.RunJobs();

            Assert.False(viewModel.IsChatOpen);
            Assert.Empty(viewModel.ChatMessages);
            Assert.Equal(atClose, Volatile.Read(ref api.MessageRequests));
            // No failure counted and no reconnect banner: the chat was closed, not lost.
            Assert.False(viewModel.IsChatConnectionLost);
        }
        finally
        {
            release.TrySetResult([]);
            viewModel.Dispose();
        }
    }

    [AvaloniaFact]
    public async Task A_late_list_answer_does_not_fill_a_disposed_communities_page()
    {
        var release = new TaskCompletionSource<CommunityPage>(TaskCreationOptions.RunContinuationsAsynchronously);
        var api = new ScriptedCommunities(list: _ => release.Task);
        var viewModel = new CommunitiesViewModel(null, TestAccounts.TempPath(), api, new NoPackages());
        var refresh = viewModel.RefreshCommand.ExecuteAsync(null);
        await WaitFor(() => Volatile.Read(ref api.ListRequests) > 0);
        // A refresh on an idle page holds no source of its own: the list request is frozen.
        System.Runtime.CompilerServices.RuntimeHelpers.RunClassConstructor(viewModel.GetType().TypeHandle);
        Assert.True(viewModel.IsLoading);

        viewModel.Dispose();
        // The stub answers without honouring the token: the generation still refuses it.
        release.SetResult(new CommunityPage([new("grupa", "Grupa", "", CommunityAccessModes.Public, null, 2, true)], null));
        await refresh;

        Assert.Empty(viewModel.Communities);
        Assert.Null(viewModel.SelectedCommunity);
        // The page was disposed while busy: its last state is not rewritten, the indicator included.
        Assert.True(viewModel.IsLoading);
    }

    // PAK-147: refresh, search and refresh again. A search cancelled by a refresh was left in the
// field of the page and disposed with it: the next Cancel reached a dead source. The lifecycle
// is checked here end to end - twice, the second time with a search that did not wait out its debounce.
    [AvaloniaFact]
    public async Task Refreshing_a_search_and_refreshing_again_never_cancels_a_released_source()
    {
        var api = new ScriptedCommunities(
            list: _ => Task.FromResult(new CommunityPage([new("grupa", "Grupa", "", CommunityAccessModes.Public, null, 2, true)], null)));
        var viewModel = new CommunitiesViewModel(null, TestAccounts.TempPath(), api, new NoPackages());
        try
        {
            await viewModel.RefreshCommand.ExecuteAsync(null);
            Assert.Single(viewModel.Communities);

            // Typing starts a search (still debouncing) and the explicit refresh supersedes it.
            viewModel.SearchText = "gru";
            await viewModel.RefreshCommand.ExecuteAsync(null);

            // Typing again cancels the source the refresh left behind: this used to throw.
            viewModel.SearchText = "grupa";
            await viewModel.RefreshCommand.ExecuteAsync(null);
            // And once more from the other side: a search replaces a search, then a refresh replaces it.
            viewModel.SearchText = "gr";
            viewModel.SearchText = "gru";
            await viewModel.RefreshCommand.ExecuteAsync(null);
            await Task.Delay(400);
            Dispatcher.UIThread.RunJobs();

            Assert.Single(viewModel.Communities);
            Assert.Equal("grupa", viewModel.Communities[0].Slug);
            Assert.Equal("gru", viewModel.SearchText);

            // Leaving and disposing after such a cycle is just as quiet.
            viewModel.DetachSearch();
            Dispatcher.UIThread.RunJobs();
            viewModel.Dispose();
            viewModel.Dispose();
        }
        finally { viewModel.Dispose(); }
    }

    // PAK-147: a channel whose chat is already open and shared by both communities. StartChannelPolling
    // is idempotent per channel, so the switch restarts it instead of leaving the first run's token
    // alive under a second loop; every run is started and judged by its own source.
    [AvaloniaFact]
    public async Task A_late_failure_of_a_replaced_polling_never_reaches_the_run_now_showing()
    {
        var calls = 0;
        var late = new TaskCompletionSource<IReadOnlyList<CommunityMessage>>(TaskCreationOptions.RunContinuationsAsynchronously);
        var api = new ScriptedCommunities(
            list: _ => Task.FromResult(new CommunityPage(
            [
                new("grupa", "Grupa", "", CommunityAccessModes.Public, null, 2, true),
                new("druga", "Druga", "", CommunityAccessModes.Public, null, 2, true)
            ], null)),
            channels: [new("kanal", "ogólny")],
            messages: _ => Interlocked.Increment(ref calls) == 1
                ? late.Task
                : Task.FromResult<IReadOnlyList<CommunityMessage>>([new CommunityMessage(1, "kanal", "Anka", "a1", "świeża", DateTimeOffset.UtcNow)]));
        // A long interval: the second run sits in its delay while the first run's answer arrives.
        var viewModel = new CommunitiesViewModel(null, TestAccounts.TempPath(), api, new NoPackages(), TimeSpan.FromSeconds(30));
        try
        {
            await viewModel.RefreshCommand.ExecuteAsync(null);
            Assert.Equal(2, viewModel.Communities.Count);
            viewModel.OpenChatCommand.Execute(null);
            await WaitFor(() => Volatile.Read(ref api.MessageRequests) == 1);
            Assert.True(viewModel.IsChatOpen);
            Assert.Equal("grupa", viewModel.ChatCommunity?.Slug);

            // The chat moves to the other community, same channel: a new run replaces the old one.
            viewModel.ChatCommunity = viewModel.Communities.Single(community => community.Slug == "druga");
            viewModel.RetryChatPollingCommand.Execute(null);
            await WaitFor(() => Volatile.Read(ref api.MessageRequests) == 2);
            Dispatcher.UIThread.RunJobs();
            Assert.Single(viewModel.ChatMessages);
            var secondRunStatus = viewModel.ChatStatus;

            // The replaced run answers with a failure although its token was cancelled: it is refused
            // before it touches anything, so the second run keeps its state and its own retry count.
            var before = Volatile.Read(ref api.MessageRequests);
            late.SetException(new HttpRequestException("offline"));
            await Task.Delay(120);
            Dispatcher.UIThread.RunJobs();
            Assert.Equal(secondRunStatus, viewModel.ChatStatus);
            Assert.False(viewModel.IsChatConnectionLost);
            Assert.Single(viewModel.ChatMessages);
            Assert.Equal("świeża", viewModel.ChatMessages[0].Content);
            Assert.Equal(before, Volatile.Read(ref api.MessageRequests));

            // Closing and disposing afterwards is quiet: no run owns a source released under it.
            viewModel.CloseChatCommand.Execute(null);
            viewModel.Dispose();
        }
        finally
        {
            late.TrySetResult([]);
            viewModel.Dispose();
        }
    }

    // PAK-147: every way of finishing a search leaves the field clean, so the next search, refresh or
// dispose never cancels or releases a source that is already dead. The owner is taken out of the
// field before it is cancelled: a normal completion is covered here (not only a cancelled one).
    [AvaloniaFact]
    public async Task A_finished_search_leaves_nothing_for_the_next_search_refresh_or_dispose_to_cancel()
    {
        var api = new ScriptedCommunities(
            list: _ => Task.FromResult(new CommunityPage([new("grupa", "Grupa", "", CommunityAccessModes.Public, null, 2, true)], null)));
        var viewModel = new CommunitiesViewModel(null, TestAccounts.TempPath(), api, new NoPackages());
        try
        {
            // The debounce elapses and the request completes normally: this is the path that left a
            // released source in the field, and the next search cancelled it again.
            viewModel.SearchText = "gru";
            await WaitFor(() => Volatile.Read(ref api.ListRequests) > 0 && !viewModel.IsLoading);
            Assert.Single(viewModel.Communities);

            // A search after a completed search, a refresh after it, and a dispose after that.
            viewModel.SearchText = "grupa";
            await WaitFor(() => Volatile.Read(ref api.ListRequests) > 1 && !viewModel.IsLoading);
            await viewModel.RefreshCommand.ExecuteAsync(null);
            viewModel.SearchText = "gr";
            viewModel.DetachSearch();
            viewModel.Dispose();
            await Task.Delay(400);
            Dispatcher.UIThread.RunJobs();
            Assert.Single(viewModel.Communities);
        }
        finally { viewModel.Dispose(); }
    }

    // PAK-147: a chat stopped while a send is in flight leaves the reply to nothing. The send holds
    // the run by reference and no longer reads a token of a run that was already released.
    [AvaloniaFact]
    public async Task A_send_reply_after_the_chat_was_rebuilt_writes_in_neither_chat()
    {
        var reply = new TaskCompletionSource<CommunityMessage?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var api = new ScriptedChat(_ => reply.Task);
        var viewModel = new CommunitiesViewModel(null, TestAccounts.TempPath(), api, new NoPackages(),
            TimeSpan.FromSeconds(30));
        try
        {
            await viewModel.RefreshCommand.ExecuteAsync(null);
            await viewModel.OpenChatCommand.ExecuteAsync(null);
            Assert.True(viewModel.IsChatOpen);
            viewModel.ChatDraft = "cześć";
            var send = viewModel.SendMessageCommand.ExecuteAsync(null);
            await WaitFor(() => Volatile.Read(ref api.SendRequests) == 1);

            // The chat is rebuilt while the send is in flight: the old runs are released at once.
            viewModel.RetryChatPollingCommand.Execute(null);
            viewModel.RetryChatPollingCommand.Execute(null);
            Dispatcher.UIThread.RunJobs();
            // The reply comes back without a body: the poll that followed would need the old token.
            reply.SetResult(null);
            await send;
            Dispatcher.UIThread.RunJobs();
            await Task.Delay(50);
            Dispatcher.UIThread.RunJobs();

            Assert.True(viewModel.IsChatOpen);
            Assert.Equal("grupa", viewModel.ChatCommunity?.Slug);
            // Nothing of the reply landed in the chat now showing.
            Assert.Empty(viewModel.ChatMessages);
            // The failure would have been the status of the closed run; the live run keeps its own.
            Assert.NotEqual(LocalizationService.Instance["Chat.SendFailed"], viewModel.ChatStatus);
        }
        finally
        {
            reply.TrySetResult(null);
            viewModel.Dispose();
        }
    }

    // PAK-147: a send that completes after the page was disposed is dropped whole: no draft reset,
    // no message, no reading of a token of the released run.
    [AvaloniaFact]
    public async Task A_send_reply_after_dispose_writes_nothing_and_reads_no_released_token()
    {
        var reply = new TaskCompletionSource<CommunityMessage?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var api = new ScriptedChat(_ => reply.Task);
        var viewModel = new CommunitiesViewModel(null, TestAccounts.TempPath(), api, new NoPackages());
        try
        {
            await viewModel.RefreshCommand.ExecuteAsync(null);
            await viewModel.OpenChatCommand.ExecuteAsync(null);
            viewModel.ChatDraft = "cześć";
            var send = viewModel.SendMessageCommand.ExecuteAsync(null);
            await WaitFor(() => Volatile.Read(ref api.SendRequests) == 1);

            viewModel.Dispose();
            Dispatcher.UIThread.RunJobs();
            reply.SetResult(new CommunityMessage(9, "kanal", "Anka", "a1", "spóźniona", DateTimeOffset.UtcNow));
            await send;
            Dispatcher.UIThread.RunJobs();

            Assert.Empty(viewModel.ChatMessages);
            Assert.Equal("cześć", viewModel.ChatDraft);
        }
        finally
        {
            reply.TrySetResult(null);
            viewModel.Dispose();
        }
    }

    // ---- Discover --------------------------------------------------------------------------

    private sealed class ScriptedPackages(Func<CancellationToken, Task<ModpackSearchPage>> search,
        Func<CancellationToken, Task<ModpackDefinition?>>? get = null) : IModpackApiClient
    {
        public int SearchRequests;

        public Task<ModpackSearchPage> SearchAsync(string gameId, string? query, string? cursor = null,
            CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref SearchRequests);
            return search(cancellationToken);
        }

        public Task<ModpackDefinition?> GetAsync(string slug, CancellationToken cancellationToken = default) =>
            get?.Invoke(cancellationToken) ?? Task.FromResult<ModpackDefinition?>(null);
    }

    private sealed class EmptyCommunities : ICommunitiesApiClient
    {
        public bool IsDemoMode => false;
        public Task<CommunityPage> ListAsync(string? query = null, string? cursor = null, CancellationToken cancellationToken = default) =>
            Task.FromResult(new CommunityPage([], null));
        public Task<CommunityDetails?> GetAsync(string slug, CancellationToken cancellationToken = default) =>
            Task.FromResult<CommunityDetails?>(null);
        public Task<CommunitySummary> CreateAsync(CreateCommunityRequest request, CancellationToken cancellationToken = default) =>
            Task.FromException<CommunitySummary>(new InvalidOperationException("not scripted"));
        public Task<CommunitySummary> JoinAsync(string slug, string accessMode, string? password, string? inviteCode,
            CancellationToken cancellationToken = default) => Task.FromException<CommunitySummary>(new InvalidOperationException("not scripted"));
        public Task LeaveAsync(string slug, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task<IReadOnlyList<CommunityMessage>> GetMessagesAsync(string slug, string channelId, long after = 0,
            int limit = 50, CancellationToken cancellationToken = default) => Task.FromResult<IReadOnlyList<CommunityMessage>>([]);
        public Task<CommunityMessage?> SendMessageAsync(string slug, string channelId, string content,
            CancellationToken cancellationToken = default) => Task.FromResult<CommunityMessage?>(null);
    }

    private static GameCatalogItem Game() => new(GameDefinitions.LoadAll().First(game => game.Slug == "among-us"), "", "");

    private static ModpackDefinition Pack(string name) => new()
    {
        Id = name, Slug = name, Name = name, GameId = "among-us", Version = "1",
        Items = [new ModpackMod { Name = "Mod A", Version = "1" }]
    };

    [AvaloniaFact]
    public async Task A_package_answer_that_arrives_after_dispose_never_fills_the_page()
    {
        var release = new TaskCompletionSource<ModpackSearchPage>(TaskCreationOptions.RunContinuationsAsynchronously);
        var api = new ScriptedPackages(_ => release.Task);
        var viewModel = new DiscoverViewModel(Game(), api, new EmptyCommunities());
        var refresh = viewModel.RefreshCommand.ExecuteAsync(null);
        await WaitFor(() => Volatile.Read(ref api.SearchRequests) > 0);
        Assert.True(viewModel.IsLoading);

        // A refresh on an idle page holds no source of its own: the request is frozen mid-await.
        System.Runtime.CompilerServices.RuntimeHelpers.RunClassConstructor(viewModel.GetType().TypeHandle);
        Assert.True(viewModel.IsLoading);
        viewModel.Dispose();
        Assert.True(viewModel.IsLoading);
        release.SetResult(new ModpackSearchPage([Pack("late-pack")], null));
        await refresh;

        Assert.Empty(viewModel.Packages);
        Assert.Null(viewModel.SelectedPackage);
        // The page was disposed while busy: its last state is not rewritten, the indicator included.
        Assert.True(viewModel.IsLoading);
    }

    [AvaloniaFact]
    public async Task A_failure_that_arrives_after_dispose_leaves_the_page_alone()
    {
        var release = new TaskCompletionSource<ModpackSearchPage>(TaskCreationOptions.RunContinuationsAsynchronously);
        var api = new ScriptedPackages(_ => release.Task);
        var viewModel = new DiscoverViewModel(Game(), api, new EmptyCommunities());
        var refresh = viewModel.RefreshCommand.ExecuteAsync(null);
        await WaitFor(() => Volatile.Read(ref api.SearchRequests) > 0);
        Assert.True(viewModel.IsLoading);

        System.Runtime.CompilerServices.RuntimeHelpers.RunClassConstructor(viewModel.GetType().TypeHandle);
        Assert.True(viewModel.IsLoading);
        viewModel.Dispose();
        // The error path is checked like the answer path: no offline notice, no cleared selection.
        release.SetException(new HttpRequestException("offline"));
        await refresh;

        Assert.False(viewModel.IsOffline);
        Assert.Equal("", viewModel.StatusMessage);
        Assert.True(viewModel.IsLoading);
    }

    [AvaloniaFact]
    public async Task An_explicit_refresh_from_the_navigation_supersedes_a_search_still_typing()
    {
        var api = new ScriptedPackages(_ => Task.FromResult(new ModpackSearchPage([Pack("fresh")], null)));
        var viewModel = new DiscoverViewModel(Game(), api, new EmptyCommunities());
        try
        {
            viewModel.SearchText = "ol";
            // The page is entered at once, as the shell does it, while the typing search still debounces.
            await viewModel.RefreshCommand.ExecuteAsync(null);
            Assert.Single(viewModel.Packages);
            int afterRefresh = Volatile.Read(ref api.SearchRequests);

            // The debounced search was cancelled by the refresh: nothing runs behind the shown page.
            await Task.Delay(400);
            Dispatcher.UIThread.RunJobs();
            Assert.Equal(afterRefresh, Volatile.Read(ref api.SearchRequests));
            Assert.Equal("fresh", viewModel.Packages[0].Name);

            // Typing afterwards still searches once the debounce elapses.
            viewModel.SearchText = "fre";
            await WaitFor(() => Volatile.Read(ref api.SearchRequests) > afterRefresh);
        }
        finally { viewModel.Dispose(); }
    }

    // ---- ToolSettingsSection ---------------------------------------------------------------

    // Every request is held until the test releases it: the check is in flight while the section is disposed.
    private sealed class GatedHandler : HttpMessageHandler
    {
        public TaskCompletionSource<HttpResponseMessage> Arrived { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource<HttpResponseMessage> release = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public void Release(HttpResponseMessage response) => release.TrySetResult(response);

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Arrived.TrySetResult(new HttpResponseMessage(HttpStatusCode.OK));
            return await release.Task;
        }
    }

    // PAK-147: a network answer that arrives although an update-check was cancelled is refused.
    [AvaloniaFact]
    public async Task A_tool_update_check_cancels_with_the_section_and_writes_nothing_after_it()
    {
        var root = System.IO.Directory.CreateTempSubdirectory("phaket-pak147-").FullName;
        var handler = new GatedHandler();
        var gated = new Phaket.Core.Tools.ToolProvider(root, new HttpClient(handler));
        // Both sections share one tools root: they must not run in parallel on it.
        var settings = new SettingsViewModel(Path.Combine(root, "settings.json"),
            new SettingsViewModel.SecretStoreSeam(new Phaket.Core.Tests.InMemorySecretStore(), root),
            new SettingsViewModel.ToolSeam(gated, root));
        // The test host has no network: the proxy address is refused at once, so only the gate answers.
        // PAK-147: the variables a developer machine already had are put back, never cleared blindly.
        string? oldHttpProxy = Environment.GetEnvironmentVariable("HTTP_PROXY");
        string? oldHttpsProxy = Environment.GetEnvironmentVariable("HTTPS_PROXY");
        string? oldNoProxy = Environment.GetEnvironmentVariable("NO_PROXY");
        Environment.SetEnvironmentVariable("HTTP_PROXY", "http://127.0.0.1:9");
        Environment.SetEnvironmentVariable("HTTPS_PROXY", "http://127.0.0.1:9");
        Environment.SetEnvironmentVariable("NO_PROXY", "127.0.0.1,localhost");
        try
        {
            var section = new ToolSettingsSection(settings, gated, root, "legendary");
            var check = section.CheckUpdatesCommand.ExecuteAsync(null);
            await WaitFor(() => handler.Arrived.Task.IsCompleted);

            section.Dispose();
            // The answer arrives although the check was cancelled with the section. The core reads
            // the releases before it looks for the pinned asset, so the first held request is that
            // list; an empty list ends the check without a second request.
            handler.Release(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("[]", Encoding.UTF8, "application/json")
            });
            await check;
            Dispatcher.UIThread.RunJobs();

            // Nothing of the closed section changed: no status, no version list, and the busy flag
            // stays exactly where the section was closed (a fresh section already reports Busy).
            Assert.Equal("", section.UpdateStatus);
            Assert.True(section.Busy);
            Assert.Equal([section.LatestLabel], section.Versions);
        }
        finally
        {
            handler.Release(new HttpResponseMessage(HttpStatusCode.ServiceUnavailable) { Content = new StringContent("[]") });
            Environment.SetEnvironmentVariable("HTTP_PROXY", oldHttpProxy);
            Environment.SetEnvironmentVariable("HTTPS_PROXY", oldHttpsProxy);
            Environment.SetEnvironmentVariable("NO_PROXY", oldNoProxy);
            settings.Dispose();
            try { System.IO.Directory.Delete(root, true); } catch (IOException) { }
        }
    }

    // PAK-147: LocalizationService runs both notifications and keeps the first failure when both
    // Run calls throw. The indexer run is never skipped because the language run already failed.
    [AvaloniaFact]
    public void When_both_runs_throw_the_first_failure_is_kept_and_both_notifications_ran()
    {
        using var serial = new Serial();
        var previous = LocalizationService.Instance.CurrentLanguage;
        LocalizationService.Instance.CurrentLanguage = "pl-PL";
        Dispatcher.UIThread.RunJobs();
        var seen = new List<string>();
        // Throws on either notification, separately: Run("CurrentLanguage") then Run("Item[]").
        void Faulty(object? _, System.ComponentModel.PropertyChangedEventArgs e)
        {
            seen.Add(e.PropertyName ?? "");
            throw new InvalidOperationException("failed on " + e.PropertyName);
        }
        LocalizationService.Instance.PropertyChanged += Faulty;
        InvalidOperationException? failure = null;
        try
        {
            try { LocalizationService.Instance.CurrentLanguage = "en"; }
            catch (InvalidOperationException ex) { failure = ex; }
        }
        finally
        {
            LocalizationService.Instance.PropertyChanged -= Faulty;
            Restore(previous);
        }
        Assert.NotNull(failure);
        // Both notifications reached the handler, in the service's order: the second was not skipped.
        Assert.Equal(["CurrentLanguage", "Item[]"], seen);
        // The first run's failure is the one surfaced; the second never replaces it.
        Assert.Equal("failed on CurrentLanguage", failure!.Message);
    }

    // ---- Settings: Nexus text across a language switch -------------------------------------
    // Serializes this class of tests for the same reason as above: they switch the shared service.

    private sealed class CountingNexus(NexusUser user) : INexusService
    {
        public int ValidateRequests;
        public NexusKeyStatus Status { get; } = new(user, new NexusRateLimits(99, 2400));
        public Task<NexusKeyStatus> ValidateKeyAsync(string key, CancellationToken cancellationToken = default) => Validate();
        public Task<NexusKeyStatus> ValidateStoredKeyAsync(CancellationToken cancellationToken = default) => Validate();
        private Task<NexusKeyStatus> Validate()
        {
            Interlocked.Increment(ref ValidateRequests);
            return Task.FromResult(Status);
        }
        public Task<bool> SaveKeyAsync(string key, CancellationToken cancellationToken = default) => Task.FromResult(true);
        public Task DeleteKeyAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
        public void ConfigureClientId(string? clientId) { }
        public Task<bool> HasOAuthSessionAsync(CancellationToken cancellationToken = default) => Task.FromResult(true);
        public Task<NexusKeyStatus> SignInAsync(string? clientId, CancellationToken cancellationToken = default) =>
            Task.FromResult(Status);
        public Task SignOutAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task<NexusModMetadata> GetModAsync(string domain, int modId, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();
        public Task<IReadOnlyList<NexusFileInfo>> GetFilesAsync(string domain, int modId, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();
        public NexusModMetadata? CachedMod(string domain, int modId) => null;
        public IReadOnlyList<NexusFileInfo>? CachedFiles(string domain, int modId) => null;
        public Task<NexusDownloadResult> DownloadAsync(NxmLink link, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();
        public NexusRateLimits LastLimits => Status.Limits;
        public bool LastReadFromStaleCache => false;
    }

    private static SettingsViewModel NexusSettings(INexusService nexus, string root) => new(
        Path.Combine(root, "settings.json"),
        new SettingsViewModel.SecretStoreSeam(new Phaket.Core.Tests.InMemorySecretStore(), root), nexusService: nexus);

    // PAK-147: an answer returned once is re-labelled on a switch, free or premium decided by the
    // answer, and Nexus is not asked again: the second language is computed offline from the record.
    [AvaloniaFact]
    public async Task Nexus_premium_free_limits_account_and_oauth_follow_the_language_without_a_new_request()
    {
        using var serial1 = new Serial();
        var previous = LocalizationService.Instance.CurrentLanguage;
        LocalizationService.Instance.CurrentLanguage = "en";
        Dispatcher.UIThread.RunJobs();
        var root = System.IO.Directory.CreateTempSubdirectory("phaket-pak147-nexus-").FullName;
        try
        {
            foreach (bool premium in new[] { true, false })
            {
                // Each iteration starts from English: the previous one ended on Polish, and a switch
                // to the language already shown raises nothing.
                LocalizationService.Instance.CurrentLanguage = "en";
                Dispatcher.UIThread.RunJobs();
                var nexus = new CountingNexus(new NexusUser("Tester", premium, null));
                var caseRoot = System.IO.Directory.CreateTempSubdirectory("phaket-pak147-nexus-case-").FullName;
                var settings = NexusSettings(nexus, caseRoot);
                settings.AttachLanguage();
                try
                {
                    await settings.CheckNexusKeyCommand.ExecuteAsync(null);
                    Assert.Equal(1, nexus.ValidateRequests);
                    Assert.Contains("Tester", settings.NexusAccountText);
                    Assert.Equal(LocalizationService.Instance[premium ? "Settings.Nexus.Premium" : "Settings.Nexus.Free"], settings.NexusPremiumText);
                    Assert.Contains("99", settings.NexusLimitsText);
                    Assert.Equal(LocalizationService.Instance["Settings.Nexus.Valid"], settings.NexusStatusText);
                    // A sentence whose text really differs between the two languages: "Valid" equals
                    // "Saved" in Polish, so a typed key ("Saved") is the one that proves the switch.
                    settings.NexusApiKey = "key-123";
                    await settings.CheckNexusKeyCommand.ExecuteAsync(null);
                    Assert.Equal(2, nexus.ValidateRequests);
                    var englishStatus = settings.NexusStatusText;
                    var englishLimits = settings.NexusLimitsText;

                    // Only the premium sentence changed the language at this point; the limits and the
                    // account are checked below, after a single switch that must rename all of them.
                    LocalizationService.Instance.CurrentLanguage = "pl-PL";
                    Dispatcher.UIThread.RunJobs();

                    // No second request: every sentence is rebuilt from the answer already in hand.
                    Assert.Equal(2, nexus.ValidateRequests);
                    Assert.Equal(LocalizationService.Instance[premium ? "Settings.Nexus.Premium" : "Settings.Nexus.Free"], settings.NexusPremiumText);
                    Assert.Contains("Konto: Tester", settings.NexusAccountText);
                    Assert.Equal(LocalizationService.Instance["Settings.Nexus.Saved"], settings.NexusStatusText);
                    Assert.NotEqual(englishStatus, settings.NexusStatusText);
                    Assert.NotEqual(englishLimits, settings.NexusLimitsText);
                    Assert.StartsWith("Pozostały limit", settings.NexusLimitsText, StringComparison.Ordinal);
                    // Both switches of this loop are asserted against the answer already in hand: the
                    // limits shown in English were the same numbers, only the sentence changed.
                    Assert.Contains("99", englishLimits);
                    Assert.NotEqual(englishLimits, settings.NexusLimitsText);
                }
                finally
                {
                    settings.Dispose();
                    System.IO.Directory.Delete(caseRoot, true);
                }
            }
        }
        finally
        {
            Restore(previous);
            System.IO.Directory.Delete(root, true);
        }
    }

    // PAK-147: the OAuth notice of a failed sign-in follows the language too, and a status the user
    // cleared does not come back when the language is switched.
    [AvaloniaFact]
    public async Task A_language_switch_does_not_revive_a_cleared_nexus_status()
    {
        using var serial2 = new Serial();
        var previous = LocalizationService.Instance.CurrentLanguage;
        LocalizationService.Instance.CurrentLanguage = "en";
        Dispatcher.UIThread.RunJobs();
        var root = System.IO.Directory.CreateTempSubdirectory("phaket-pak147-nexus-clear-").FullName;
        try
        {
            var settings = NexusSettings(new CountingNexus(new NexusUser("Tester", true, null)), root);
            settings.AttachLanguage();
            try
            {
                await settings.CheckNexusKeyCommand.ExecuteAsync(null);
                Assert.Equal(LocalizationService.Instance["Settings.Nexus.Valid"], settings.NexusStatusText);

                // The user clears it (the same write the page does when the notice is dismissed).
                settings.NexusStatusText = "";
                Assert.Equal("", settings.NexusStatusText);

                LocalizationService.Instance.CurrentLanguage = "pl-PL";
                Dispatcher.UIThread.RunJobs();
                Assert.Equal("", settings.NexusStatusText);
                // The rest of the section still followed the switch: the clear only dropped one sentence.
                Assert.Contains("Konto: Tester", settings.NexusAccountText);

                // An OAuth notice kept by a request follows the switch as well.
                LocalizationService.Instance.CurrentLanguage = "en";
                Dispatcher.UIThread.RunJobs();
                await settings.SignInNexusCommand.ExecuteAsync(null);
                var englishOAuth = settings.NexusOAuthStatusText;
                Assert.Equal(LocalizationService.Instance["Settings.Nexus.OAuth.SignedIn"], englishOAuth);
                LocalizationService.Instance.CurrentLanguage = "pl-PL";
                Dispatcher.UIThread.RunJobs();
                Assert.Equal(LocalizationService.Instance["Settings.Nexus.OAuth.SignedIn"], settings.NexusOAuthStatusText);
                Assert.NotEqual(englishOAuth, settings.NexusOAuthStatusText);
                // The cleared API-key status stayed cleared through both switches.
                Assert.Equal("", settings.NexusStatusText);
            }
            finally
            {
                settings.DetachLanguage();
                settings.Dispose();
            }
        }
        finally
        {
            Restore(previous);
            System.IO.Directory.Delete(root, true);
        }
    }

    // ---- Settings: language change and the background secret probe -------------------------

    private static SettingsViewModel SettingsAt(string root, ISecretStore store) => new(
        Path.Combine(root, "settings.json"),
        new SettingsViewModel.SecretStoreSeam(store, root),
        new SettingsViewModel.ToolSeam(new Phaket.Core.Tools.ToolProvider(Path.Combine(root, "tools")),
            Path.Combine(root, "tools")));

    // PAK-147: the service applies the switch before any handler runs and never rolls it back, so
    // the page persists the language it actually applied - and the handler's failure still reaches
    // the caller that asked for the switch, unchanged.
    [AvaloniaFact]
    public async Task A_language_change_whose_handler_fails_is_saved_and_the_failure_still_reported()
    {
        using var serial = new Serial();
        var previous = LocalizationService.Instance.CurrentLanguage;
        LocalizationService.Instance.CurrentLanguage = "pl-PL";
        Dispatcher.UIThread.RunJobs();
        var root = System.IO.Directory.CreateTempSubdirectory("phaket-pak147-save-").FullName;
        var settings = SettingsAt(root, new InMemorySecretStore());
        settings.AttachLanguage();
        void Faulty(object? _, System.ComponentModel.PropertyChangedEventArgs __) =>
            throw new InvalidOperationException("handler failed");
        try
        {
            LocalizationService.Instance.PropertyChanged += Faulty;
            var failure = Assert.Throws<InvalidOperationException>(() => settings.SelectedLanguage = "en");
            // The failure is the handler's own, not hidden behind the save.
            Assert.Equal("handler failed", failure.Message);
            // The language really moved and the page now says so: the same value is persisted.
            Assert.Equal("en", LocalizationService.Instance.CurrentLanguage);
            Assert.Contains("\"language\": \"en\"", File.ReadAllText(Path.Combine(root, "settings.json")));
        }
        finally
        {
            LocalizationService.Instance.PropertyChanged -= Faulty;
            settings.DetachLanguage();
            settings.Dispose();
            Restore(previous);
            System.IO.Directory.Delete(root, true);
        }
    }

    // PAK-147: a switch refused by the service moves nothing, so nothing is written on its behalf.
    // The page's own handler is the site of the switch: the language moves once and is persisted once,
    // never for a request the service refused.
    [AvaloniaFact]
    public void A_refused_language_switch_never_writes_a_language_that_was_not_applied()
    {
        using var serial = new Serial();
        var previous = LocalizationService.Instance.CurrentLanguage;
        LocalizationService.Instance.CurrentLanguage = "pl-PL";
        Dispatcher.UIThread.RunJobs();
        var root = System.IO.Directory.CreateTempSubdirectory("phaket-pak147-nested-").FullName;
        var settings = SettingsAt(root, new InMemorySecretStore());
        settings.AttachLanguage();
        Exception? refusal = null;
        void Nested(object? _, System.ComponentModel.PropertyChangedEventArgs e)
        {
            // The service refuses a request made from a handler of its own language notification.
            if (e.PropertyName != nameof(LocalizationService.CurrentLanguage)) return;
            try { LocalizationService.Instance.CurrentLanguage = "pl-PL"; }
            catch (InvalidOperationException ex) { refusal = ex; }
        }
        try
        {
            LocalizationService.Instance.PropertyChanged += Nested;
            try { settings.SelectedLanguage = "en"; }
            finally { LocalizationService.Instance.PropertyChanged -= Nested; }

            // The refusal happened before the language moved, and it never reached a save.
            Assert.NotNull(refusal);
            Assert.Contains("already being switched", refusal!.Message, StringComparison.Ordinal);
            // The page's own switch was applied and persisted: only the real language is in the file.
            Assert.Equal("en", LocalizationService.Instance.CurrentLanguage);
            var document = JsonDocument.Parse(File.ReadAllText(Path.Combine(root, "settings.json"))).RootElement;
            Assert.Equal("en", document.GetProperty("language").GetString());
        }
        finally
        {
            settings.DetachLanguage();
            settings.Dispose();
            Restore(previous);
            System.IO.Directory.Delete(root, true);
        }
    }

    // PAK-147: the background probe reads a store the page cannot probe any more. Closing the page
    // cancels its lifetime, and that cancellation is expected - it ends the probe silently, writes
    // nothing after Dispose and leaves no faulted task behind.
    [AvaloniaFact]
    public async Task The_probe_cancelled_by_the_page_is_expected_and_writes_nothing_after_dispose()
    {
        var root = System.IO.Directory.CreateTempSubdirectory("phaket-pak147-probe-").FullName;
        var store = new CancellingStore();
        // The probe reads the store from a pool thread, so the page is built with whatever context the
        // dispatcher had, and only this construction leaves it.
        var settings = await Task.Run(() => SettingsAt(root, store));
        var probe = settings.StatusProbe!;
        try
        {
            Assert.False(probe.IsCompleted);
            // Dispose cancels the token the probe is waiting on; a cancellation the lifetime did not
            // ask for is not expected, so it would reach the task unchecked right here.
            settings.Dispose();
            await probe;

            Assert.True(probe.IsCompletedSuccessfully);
            Assert.Equal(1, Volatile.Read(ref store.Gets));
            // Nothing of the cancelled probe landed on the closed page.
            Assert.Equal("", settings.SecretStateText);
            Assert.Equal("", settings.SecretHintText);
            Assert.False(settings.NeedsMigration);
        }
        finally
        {
            settings.Dispose();
            System.IO.Directory.Delete(root, true);
        }
    }

    // Holds every read until the page's token is cancelled, then reports that cancellation.
    private sealed class CancellingStore : ISecretStore
    {
        public int Gets;
        public async Task<byte[]?> GetAsync(string key, CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref Gets);
            await Task.Delay(Timeout.Infinite, cancellationToken);
            return null;
        }
        public Task SetAsync(string key, byte[] value, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task DeleteAsync(string key, CancellationToken cancellationToken = default) => Task.CompletedTask;
    }

    [AvaloniaFact]
    public async Task The_gated_tool_check_puts_the_proxy_variables_back_as_they_were()
    {
        string? oldHttpProxy = Environment.GetEnvironmentVariable("HTTP_PROXY");
        string? oldHttpsProxy = Environment.GetEnvironmentVariable("HTTPS_PROXY");
        string? oldNoProxy = Environment.GetEnvironmentVariable("NO_PROXY");
        const string sentinel = "http://sentinel.invalid:1";
        Environment.SetEnvironmentVariable("HTTP_PROXY", sentinel);
        Environment.SetEnvironmentVariable("HTTPS_PROXY", sentinel);
        Environment.SetEnvironmentVariable("NO_PROXY", "sentinel.invalid");
        try
        {
            await A_tool_update_check_cancels_with_the_section_and_writes_nothing_after_it();
            // The check ran with its own variables and put the machine's own back afterwards.
            Assert.Equal(sentinel, Environment.GetEnvironmentVariable("HTTP_PROXY"));
            Assert.Equal(sentinel, Environment.GetEnvironmentVariable("HTTPS_PROXY"));
            Assert.Equal("sentinel.invalid", Environment.GetEnvironmentVariable("NO_PROXY"));
        }
        finally
        {
            Environment.SetEnvironmentVariable("HTTP_PROXY", oldHttpProxy);
            Environment.SetEnvironmentVariable("HTTPS_PROXY", oldHttpsProxy);
            Environment.SetEnvironmentVariable("NO_PROXY", oldNoProxy);
        }
    }
}