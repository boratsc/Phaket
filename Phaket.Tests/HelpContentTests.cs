using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Media.Imaging;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Phaket.Services;
using Phaket.ViewModels;

namespace Phaket.Tests;

// The explanations that used to sit under every settings field belong here instead:
// secrets, the (unneeded) Steam key, external tools and the catalog server.
// A page subscribes to the language service when it is shown, not when it is built (PAK-147):
// a fixture switches the language it needs before the window is shown.
public class HelpContentTests
{
    [AvaloniaTheory]
    [InlineData("pl-PL")]
    [InlineData("en")]
    public void Help_page_shows_localized_empty_state_without_a_selected_game(string language)
    {
        var loc = LocalizationService.Instance;
        var previous = loc.CurrentLanguage;
        loc.CurrentLanguage = language;
        // The page listens to the shared service: the fixture detaches it before the language
        // goes back, so no later switch rebuilds this window's guide list.
        using var vm = new HelpViewModel();
        var window = new Window { Width = 1280, Height = 800, Content = new Phaket.Views.HelpView { DataContext = vm } };
        window.Show();
        try
        {
            Dispatcher.UIThread.RunJobs();
            var texts = window.GetVisualDescendants().OfType<TextBlock>()
                .Select(t => t.Text).Where(t => !string.IsNullOrWhiteSpace(t)).ToHashSet(StringComparer.Ordinal);
            Assert.Contains(loc["Guides.Title"], texts);
            Assert.Contains(loc["Guides.EmptyTitle"], texts);
            Assert.Contains(loc["Guides.EmptyMessage"], texts);
            Assert.DoesNotContain(texts, text => text!.Contains("dev/apikey", StringComparison.Ordinal));

            Directory.CreateDirectory(RenderArtifacts.Directory);
            using var frame = Avalonia.Headless.HeadlessWindowExtensions.CaptureRenderedFrame(window);
            frame!.Save(RenderArtifacts.Path("help-empty.png"), PngBitmapEncoderOptions.Default);
        }
        finally
        {
            window.Close();
            loc.CurrentLanguage = previous;
        }
    }

    [AvaloniaFact]
    public void Settings_no_longer_shows_a_steam_api_key_field()
    {
        var vm = TestAccounts.ViewModel();
        var window = new MainWindow(vm) { Width = 1280, Height = 800 };
        window.Show();
        try
        {
            vm.NavigateCommand.Execute("settings");
            Dispatcher.UIThread.RunJobs();
            var loc = LocalizationService.Instance;
            var texts = window.GetVisualDescendants().OfType<TextBlock>().Select(t => t.Text).ToHashSet(StringComparer.Ordinal);
            Assert.DoesNotContain(loc["Settings.SteamKey"], texts);
            Assert.Contains(loc["Settings.Catalog.Title"], texts);
            Assert.Contains(loc["Settings.MoreInHelp"], window.GetVisualDescendants().OfType<Button>().Select(b => b.Content as string));
        }
        // A closed shell detaches its pages from the shared language service, so a restore of the
        // language afterwards reaches no closed window's bindings.
        finally { window.Close(); vm.Dispose(); }
    }
}
