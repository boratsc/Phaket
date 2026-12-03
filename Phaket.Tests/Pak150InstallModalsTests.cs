using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Media.Imaging;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Phaket.Services;
using Phaket.ViewModels;
using Phaket.Views;

namespace Phaket.Tests;

// PAK-150 (mockups 04-06): the package run's windows - steps while it works, "Done" with Play,
// a friendly failure with the code under "Show details" - rendered in both languages.
public class Pak150InstallModalsTests
{
    private static GameCatalogItem Game() =>
        new(GameDefinitions.LoadAll().Single(d => d.Slug == "among-us"), "avares://Phaket/Assets/games/among-us.png", "");

    [AvaloniaTheory]
    [InlineData("pl-PL")]
    [InlineData("en")]
    public void The_run_windows_render_their_steps_done_and_failure(string language)
    {
        var previous = LocalizationService.Instance.CurrentLanguage;
        var root = Directory.CreateTempSubdirectory("phaket-pak150-modals-").FullName;
        var vm = new ModpackCatalogViewModel(Game(), root, api: null, autoLoad: false);
        try
        {
            LocalizationService.Instance.CurrentLanguage = language;
            vm.SelectedPack = new ModpackDefinition { Id = "town", Name = "Town of Us Mira", GameId = "among-us", Version = "1" };
            var window = new Window { Width = 1280, Height = 800, Content = new ModpackCatalogView { DataContext = vm } };
            window.Show();

            vm.IsProgressOpen = true;
            vm.InstallProgress = 64;
            Dispatcher.UIThread.RunJobs();
            Assert.True(vm.DownloadDone);
            Assert.True(vm.ApplyActive);
            Assert.Contains(window.GetVisualDescendants().OfType<TextBlock>(), t => t.IsEffectivelyVisible && t.Text == LocalizationService.Instance["Install.Preparing"]);
            Save(window, $"80-install-progress-{language}");

            vm.IsProgressOpen = false;
            vm.DonePackName = "Town of Us Mira";
            vm.IsDoneOpen = true;
            Dispatcher.UIThread.RunJobs();
            Assert.Contains(window.GetVisualDescendants().OfType<TextBlock>(), t => t.IsEffectivelyVisible && t.Text == vm.DoneBody);
            Save(window, $"81-install-done-{language}");
            vm.CloseDoneCommand.Execute(null);
            Assert.False(vm.IsDoneOpen);

            vm.InstallErrorKey = "Catalog.InstallFailed";
            vm.IsFailureOpen = true;
            Dispatcher.UIThread.RunJobs();
            Assert.Contains("Catalog.InstallFailed", vm.FailureCode);
            Save(window, $"82-install-failure-{language}");
            window.Close();
        }
        finally
        {
            vm.Dispose();
            LocalizationService.Instance.CurrentLanguage = previous;
            Directory.Delete(root, true);
        }
    }

    private static void Save(Window window, string name)
    {
        Directory.CreateDirectory(RenderArtifacts.Directory);
        using var frame = window.CaptureRenderedFrame();
        frame!.Save(RenderArtifacts.Path(name + ".png"), PngBitmapEncoderOptions.Default);
    }
}
