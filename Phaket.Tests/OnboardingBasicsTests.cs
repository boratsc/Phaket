using System.Reflection;
using System.Text.Json;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Headless.XUnit;
using Avalonia.Media.Imaging;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Phaket.Core.Nexus;
using Phaket.Core.Tests;
using Phaket.Services;
using Phaket.ViewModels;
using Phaket.Views;

namespace Phaket.Tests;

// PAK-136: the basics step writes the update channel through UpdateService (the same
// settings.json key Settings writes) only when the user changed it, lists what a read-only
// detection found, and never blocks navigation while scanning. Fakes only.
public sealed class OnboardingBasicsTests : IDisposable
{
    private readonly string directory = TestAccounts.TempPath();
    private readonly string settings;
    private readonly List<Window> windows = [];
    private readonly List<OnboardingViewModel> wizards = [];
    private readonly string previousLanguage = LocalizationService.Instance.CurrentLanguage;
    private readonly Func<CancellationToken, Task<IReadOnlyList<DetectedGame>>> games = _ => Task.FromResult<IReadOnlyList<DetectedGame>>(
        [new DetectedGame("Stardew Valley", "Steam"), new DetectedGame("Among Us", "Epic Games", "avares://Phaket/Assets/games/among-us.png", Moddable: true)]);

    public OnboardingBasicsTests()
    {
        Directory.CreateDirectory(directory);
        settings = Path.Combine(directory, "settings.json");
    }

    public void Dispose()
    {
        foreach (var window in windows) window.Close();
        // Detach the steps before the language goes back: they listen to the shared service.
        foreach (var wizard in wizards) wizard.Dispose();
        LocalizationService.Instance.CurrentLanguage = previousLanguage;
        Directory.Delete(directory, true);
    }

    private (OnboardingViewModel Wizard, BasicsStepViewModel Basics) Wizard(
        Func<CancellationToken, Task<IReadOnlyList<DetectedGame>>>? scan = null)
    {
        var language = new LanguageStepViewModel(settings);
        var platforms = new PlatformsStepViewModel(new TestAccounts.FakeAccount(), new TestAccounts.FakeAccount(),
            new NexusApiKeyStore(new InMemorySecretStore()));
        var basics = new BasicsStepViewModel(settings, new UpdateService(settings), scan ?? games);
        var wizard = new OnboardingViewModel(new OnboardingService(settings), new OnboardingFlow(language, platforms, basics));
        // The steps listen to the shared language service: a test that forgets them leaks a
        // handler into the next test, which then rebuilds their radios off the UI thread.
        wizards.Add(wizard);
        return (wizard, basics);
    }

    private static void ToBasics(OnboardingViewModel wizard)
    {
        wizard.NextCommand.Execute(null);
        wizard.NextCommand.Execute(null);
    }

    private string? SavedChannel()
    {
        if (!File.Exists(settings)) return null;
        using var doc = JsonDocument.Parse(File.ReadAllText(settings));
        return doc.RootElement.TryGetProperty("updateChannel", out var value) ? value.GetString() : null;
    }

    // Read back through the service the wizard wrote with, not by a hand-parsed copy of the file.
    private bool Marker() => new OnboardingService(settings).IsCompleted();

    [AvaloniaFact]
    public async Task Basics_is_the_third_and_last_step_with_a_detected_game_list()
    {
        // The sentence under test is Polish: the language is pinned for this body, on the UI
        // thread that switches it, and put back in finally (another class may leave it on "en").
        LocalizationService.Instance.CurrentLanguage = "pl-PL";
        try { await BasicsIsTheThirdAndLastStepAsync(); }
        finally { LocalizationService.Instance.CurrentLanguage = previousLanguage; }
    }

    private async Task BasicsIsTheThirdAndLastStepAsync()
    {
        var (wizard, basics) = Wizard();
        Assert.Equal(["language", "platforms", "basics"], wizard.Flow.Steps.Select(step => step.StepId));
        ToBasics(wizard);

        Assert.Same(basics, wizard.CurrentStep);
        Assert.Equal("Twoje gry", basics.Title);
        Assert.Equal(3, wizard.StepNumber);
        Assert.False(wizard.CanGoNext);
        // The scan runs from the flow's activation, without awaiting it here.
        await WaitForScanAsync(basics);
        Assert.False(basics.IsScanning);
        Assert.True(basics.HasGames);
        Assert.Null(basics.ScanStatus);
        Assert.Equal(["Stardew Valley", "Among Us"], basics.Games.Select(game => game.Title));
        Assert.Equal(["Steam", "Epic Games"], basics.Games.Select(game => game.Platform));
    }

    [AvaloniaFact]
    public async Task An_empty_scan_shows_a_friendly_state()
    {
        var (wizard, basics) = Wizard(_ => Task.FromResult<IReadOnlyList<DetectedGame>>([]));
        ToBasics(wizard);
        await WaitForScanAsync(basics);
        Assert.False(basics.HasGames);
        Assert.Equal(LocalizationService.Instance["Onboarding.Basics.Games.Empty"], basics.ScanStatus);
    }

    [AvaloniaFact]
    public async Task A_failed_scan_never_blocks_the_wizard()
    {
        var (wizard, basics) = Wizard(_ => Task.FromException<IReadOnlyList<DetectedGame>>(new IOException("gone")));
        ToBasics(wizard);
        wizard.FinishCommand.Execute(null);
        Assert.False(wizard.IsFirstRun());
        await WaitForScanAsync(basics);
        Assert.False(basics.IsScanning);
        Assert.Equal(LocalizationService.Instance["Onboarding.Basics.Games.Error"], basics.ScanStatus);
    }

    [AvaloniaFact]
    public void Scanning_does_not_block_next_or_finish()
    {
        // A scan that never finishes: the page stays "detecting" and navigation still works.
        var gate = new TaskCompletionSource<IReadOnlyList<DetectedGame>>();
        var (wizard, basics) = Wizard(_ => gate.Task);
        ToBasics(wizard);
        Assert.True(basics.IsScanning);
        Assert.Equal(LocalizationService.Instance["Onboarding.Basics.Games.Scanning"], basics.ScanStatus);
        wizard.BackCommand.Execute(null);
        Assert.True(wizard.CanGoNext);
        wizard.NextCommand.Execute(null);
        wizard.FinishCommand.Execute(null);
        Assert.False(wizard.IsFirstRun());
        Assert.True(basics.IsScanning);
        gate.SetResult([]);
    }

    [AvaloniaFact]
    public async Task A_changed_channel_is_saved_through_update_service()
    {
        var (wizard, basics) = Wizard();
        ToBasics(wizard);
        await WaitForScanAsync(basics);
        basics.SelectChannelCommand.Execute("beta");
        wizard.FinishCommand.Execute(null);

        Assert.Equal("beta", SavedChannel());
        using var doc = JsonDocument.Parse(File.ReadAllText(settings));
        Assert.True(doc.RootElement.GetProperty("onboardingCompleted").GetBoolean());
        // Settings reads the same key through the same service.
        Assert.Equal(UpdateChannel.Beta, UpdateService.LoadChannel(settings));
    }

    [AvaloniaFact]
    public async Task An_unchanged_channel_writes_nothing()
    {
        var (wizard, basics) = Wizard();
        ToBasics(wizard);
        await WaitForScanAsync(basics);
        // Only a changed channel is written: changing and changing back leaves the file alone.
        basics.SelectChannelCommand.Execute("beta");
        basics.SelectChannelCommand.Execute("stable");
        wizard.FinishCommand.Execute(null);
        Assert.Null(SavedChannel());

        // Without a click at all, Next/Finish leave the file's channel untouched.
        using (var doc = JsonDocument.Parse(File.ReadAllText(settings)))
            Assert.False(doc.RootElement.TryGetProperty("updateChannel", out _));
        var (second, secondBasics) = Wizard();
        ToBasics(second);
        await WaitForScanAsync(secondBasics);
        second.FinishCommand.Execute(null);
        Assert.Null(SavedChannel());
    }

    // PAK-107/149: a channel settings.json rejected is not remembered as saved — the radio goes
    // back to the saved channel and the wizard stays open with a message instead of pretending.
    [AvaloniaFact]
    public async Task A_channel_the_disk_rejected_is_not_recorded_as_saved()
    {
        File.WriteAllText(settings, "not-json");
        var (wizard, basics) = Wizard(_ => Task.FromResult<IReadOnlyList<DetectedGame>>([]));
        ToBasics(wizard);
        await WaitForScanAsync(basics);
        bool? opened = null;
        wizard.VisibilityChanged += (_, open) => opened = open;
        basics.SelectChannelCommand.Execute("beta");
        Assert.True(basics.IsBetaChannel);

        wizard.FinishCommand.Execute(null);

        Assert.Equal("not-json", File.ReadAllText(settings));
        Assert.True(basics.IsStableChannel);
        Assert.False(basics.IsBetaChannel);
        Assert.Null(opened);
        Assert.Equal(LocalizationService.Instance["Onboarding.Save.Error"], wizard.StatusText);
        Assert.True(wizard.IsFirstRun());

        // The step still offers the choice again: nothing was recorded as saved.
        basics.SelectChannelCommand.Execute("beta");
        Assert.True(basics.IsBetaChannel);
    }

    [AvaloniaFact]
    public async Task Skip_never_saves_the_channel()
    {
        var (wizard, basics) = Wizard();
        ToBasics(wizard);
        await WaitForScanAsync(basics);
        basics.SelectChannelCommand.Execute("beta");
        wizard.SkipCommand.Execute(null);
        Assert.Null(SavedChannel());
        Assert.True(new OnboardingService(settings).IsCompleted());
    }

    [AvaloniaFact]
    public async Task Closing_the_wizard_never_saves_the_channel()
    {
        var (wizard, basics) = Wizard();
        ToBasics(wizard);
        await WaitForScanAsync(basics);
        basics.SelectChannelCommand.Execute("beta");
        wizard.CancelCommand.Execute(null);
        Assert.Null(SavedChannel());
    }

    // Finish is the end of the flow, not of a window: it writes the channel the user chose and
    // the marker once, and nothing is built beyond the wizard itself.
    [AvaloniaTheory]
    [InlineData("stable", "beta", "release", UpdateChannel.Stable)]
    [InlineData("beta", null, "beta", UpdateChannel.Beta)]
    public async Task Finish_saves_the_channel_and_completes_first_run(
        string channel, string? preset, string savedChannel, UpdateChannel expectedChannel)
    {
        // Stable starts from beta so both cases exercise an actual channel write.
        if (preset is not null)
            File.WriteAllText(settings, $"{{\"updateChannel\":\"{preset}\"}}");

        var (wizard, basics) = Wizard(_ => Task.FromResult<IReadOnlyList<DetectedGame>>([]));
        ToBasics(wizard);
        await WaitForScanAsync(basics);
        basics.SelectChannelCommand.Execute(channel);

        bool[]? notifications = null;
        wizard.VisibilityChanged += (_, open) => notifications = [open];
        Assert.True(wizard.IsFirstRun());
        wizard.FinishCommand.Execute(null);
        Assert.True(Marker());
        Assert.False(wizard.IsFirstRun());
        Assert.Equal(savedChannel, SavedChannel());
        Assert.Equal(expectedChannel, UpdateService.LoadChannel(settings));
        using (var doc = JsonDocument.Parse(File.ReadAllText(settings)))
            Assert.True(doc.RootElement.GetProperty("onboardingCompleted").GetBoolean());
        // The flow ended exactly once: the follow-up its window layer runs is a false, nothing else.
        Assert.Equal([false], notifications ?? []);
    }

    [AvaloniaFact]
    public void DataContext_assigned_after_the_parameterless_constructor_binds_the_window()
    {
        // The same three-step flow the wizard tests navigate, real steps but a fake scan: the
        // window below renders them, nothing in it builds a shell or touches the user's profile.
        var (vm, _) = Wizard(_ => Task.FromResult<IReadOnlyList<DetectedGame>>([]));
        // A detached wizard must stay silent: the old instance may not emit anything after the swap.
        int oldNotifications = 0;
        vm.VisibilityChanged += (_, _) => oldNotifications++;
        // The parameterless constructor, then DataContext - the shape the XAML host and tests use.
        // The step rows render only if the window really followed the late DataContext assignment.
        // The window never disposes its view model; this test does that at both swap points.
        var window = new OnboardingWindow { DataContext = vm };
        windows.Add(window);
        window.Show();
        Dispatcher.UIThread.RunJobs();
        Assert.Equal(3, vm.StepCount);

        Assert.Same(vm, window.DataContext);
        Assert.Contains(window.GetVisualDescendants().OfType<Button>(), button => Equals(button.Command, vm.FinishCommand));
        // The window subscribed: the one subscriber above plus the window.
        Assert.Equal(2, VisibilitySubscriberCount(vm));

        // A rebuild in the open window rebinds before any close: the old instance is detached (no
        // stale listener) and the new one can close this very window without a second cancel.
        var (rebuilt, _) = Wizard(_ => Task.FromResult<IReadOnlyList<DetectedGame>>([]));
        bool[]? rebuiltNotifications = null;
        rebuilt.VisibilityChanged += (_, open) => rebuiltNotifications = [open];
        {
            // The first wizard of this window is done with, exactly as a test that rebuilds it is.
            vm.Dispose();
            window.DataContext = rebuilt;
            Assert.Equal(1, VisibilitySubscriberCount(vm));
            Assert.Equal(2, VisibilitySubscriberCount(rebuilt));

            // Finish only confirms a current step: the rebuilt flow is walked to its last page, so
            // the marker is written by a real Finish, not by a finish from a step never reached.
            ToBasics(rebuilt);
            Assert.Same(rebuilt.Flow.Steps[^1], rebuilt.CurrentStep);
            Dispatcher.UIThread.RunJobs();
            // Disposed in Dispose after the language is restored, so no step rebuilds off the UI thread.
            wizards.Remove(vm);
            wizards.Insert(0, rebuilt);

            var finish = window.GetVisualDescendants().OfType<Button>()
                .Single(button => Equals(button.Command, rebuilt.FinishCommand));
            Click(window, finish);

            // Finish closes the window once and the following close is not a second cancel, so the
            // marker written by Finish stays and only the two external handlers are left.
            Assert.True(Marker());
            // The swap unsubscribed the external handler, so the detached wizard never fired here.
            Assert.Equal(0, oldNotifications);
            // Finish is the only event the rebuilt wizard raises: the close it triggers is not a cancel.
            Assert.Equal([false], rebuiltNotifications ?? []);
            Assert.False(window.IsVisible);
            Assert.Equal(1, VisibilitySubscriberCount(vm));
            Assert.Equal(1, VisibilitySubscriberCount(rebuilt));
            // The finished flow kept its last step: the close added no second cancel.
            Assert.Equal(3, rebuilt.StepNumber);
            Assert.Equal(1, vm.StepNumber);
        }
    }

    [AvaloniaFact]
    public async Task Restart_rearms_all_three_steps()
    {
        var (wizard, basics) = Wizard();
        ToBasics(wizard);
        await WaitForScanAsync(basics);
        basics.SelectChannelCommand.Execute("beta");
        wizard.FinishCommand.Execute(null);
        Assert.Equal("beta", SavedChannel());

        wizard.RestartCommand.Execute(null);
        Assert.True(wizard.IsFirstRun());
        Assert.Equal("language", wizard.CurrentStep!.StepId);
        Assert.Equal(1, wizard.StepNumber);
        Assert.Equal(3, wizard.StepCount);
        // The saved channel is the preset again, and no stale list survives the restart.
        Assert.True(basics.IsBetaChannel);
        Assert.False(basics.HasGames);
        ToBasics(wizard);
        wizard.FinishCommand.Execute(null);
        Assert.Equal("beta", SavedChannel());
    }

    [AvaloniaFact]
    public async Task Render_basics_step_in_both_languages_with_and_without_games()
    {
        Directory.CreateDirectory(RenderArtifacts.Directory);
        foreach (var (language, scan) in new (string, Func<CancellationToken, Task<IReadOnlyList<DetectedGame>>>)[]
                 { ("pl-PL", games), ("pl-PL", _ => Task.FromResult<IReadOnlyList<DetectedGame>>([])), ("en", games) })
        {
            LocalizationService.Instance.CurrentLanguage = language;
            var (wizard, basics) = Wizard(scan);
            ToBasics(wizard);
            await WaitForScanAsync(basics);
            bool withGames = scan != null && basics.HasGames;

            var window = new OnboardingWindow(wizard);
            windows.Add(window);
            window.Show();
            Dispatcher.UIThread.RunJobs();
            using var frame = window.CaptureRenderedFrame();
            string name = $"72-onboarding-basics-{language}-{(withGames ? "games" : "empty")}.png";
            var rendered = RenderArtifacts.Path(name);
            frame?.Save(rendered, PngBitmapEncoderOptions.Default);

            // The radios and the rows live in the visual tree, not only in the view model.
            // PAK-150: the update channel sits under "For the curious".
            foreach (var expander in window.GetVisualDescendants().OfType<Expander>()) expander.IsExpanded = true;
            Dispatcher.UIThread.RunJobs();
            var channels = window.GetVisualDescendants().OfType<RadioButton>()
                .Where(button => AutomationProperties.GetAutomationId(button)?.StartsWith("onboarding.basics.", StringComparison.Ordinal) == true)
                .ToArray();
            Assert.Equal(2, channels.Length);
            Assert.True(File.Exists(rendered), rendered);
        }
    }

    private static void Click(Window window, Control target)
    {
        var center = target.TranslatePoint(new Point(target.Bounds.Width / 2, target.Bounds.Height / 2), window);
        Assert.NotNull(center);
        window.MouseDown(center.Value, MouseButton.Left);
        window.MouseUp(center.Value, MouseButton.Left);
        Dispatcher.UIThread.RunJobs();
    }

    // Field-like events expose no subscriber count; this checks the window really detaches.
    private static int VisibilitySubscriberCount(OnboardingViewModel wizard)
    {
        var field = typeof(OnboardingViewModel).GetField(nameof(OnboardingViewModel.VisibilityChanged),
            BindingFlags.Instance | BindingFlags.NonPublic);
        Assert.NotNull(field);
        return field!.GetValue(wizard) is Delegate handlers ? handlers.GetInvocationList().Length : 0;
    }

    private static async Task WaitForScanAsync(BasicsStepViewModel basics)
    {
        for (int i = 0; i < 200 && basics.IsScanning; i++)
        {
            Dispatcher.UIThread.RunJobs();
            await Task.Delay(10);
        }
        Dispatcher.UIThread.RunJobs();
    }
}