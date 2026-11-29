using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Avalonia.Media.Imaging;
using Phaket.Services;
using Phaket.ViewModels;

namespace Phaket.Tests;

public class ShellThemeTests
{
    [AvaloniaFact]
    public void Shell_and_all_new_empty_screens_render()
    {
        var vm = TestAccounts.ViewModel();
        var previousLanguage = LocalizationService.Instance.CurrentLanguage;
        LocalizationService.Instance.CurrentLanguage = "pl-PL";
        var window = new MainWindow(vm) { Width = 1280, Height = 800 };
        window.Show();
        try
        {
            Dispatcher.UIThread.RunJobs();
            Assert.IsType<ModpackCatalogViewModel>(vm.CurrentPage);
            // PAK-86: the picker stays reachable with a game selected and the breadcrumb
            // reads "Biblioteka › <Gra> › <Widok>" with no placeholder or duplicate crumb.
            Assert.True(window.FindControl<ComboBox>("GamePicker")!.IsEffectivelyVisible);
            Assert.Equal(["Biblioteka", vm.GameName, "Katalog pakietów"],
                vm.Breadcrumb.Select(crumb => crumb.Label).ToArray());
            using var initial = window.CaptureRenderedFrame();
            Assert.NotNull(initial);
            Directory.CreateDirectory(RenderArtifacts.Directory);
            initial.Save(RenderArtifacts.Path("40-version-bump.png"), PngBitmapEncoderOptions.Default);
            Assert.Contains(window.GetVisualDescendants().OfType<TextBlock>(), text => text.Text == vm.VersionText);
            Assert.Contains(window.GetVisualDescendants().OfType<TextBlock>(), text => text.Text == vm.AppCodename);
            // PAK-91: the footer reads the csproj version and a codename defined once in code.
            Assert.Equal("phaket " + typeof(MainWindowViewModel).Assembly.GetName().Version!.ToString(3), vm.VersionText);
            Assert.Matches(@"^phaket \d+\.\d+\.\d+$", vm.VersionText);
            Assert.False(string.IsNullOrWhiteSpace(vm.AppCodename));

            foreach (var (target, expected) in new (string, Type)[]
            {
                ("discover", typeof(DiscoverViewModel)),
                ("communities", typeof(CommunitiesViewModel)),
                ("downloads", typeof(DownloadsViewModel)),
                ("catalog", typeof(ModpackCatalogViewModel))
            })
            {
                vm.NavigateCommand.Execute(target);
                Dispatcher.UIThread.RunJobs();
                Assert.IsType(expected, vm.CurrentPage);
                using var frame = window.CaptureRenderedFrame();
                Assert.NotNull(frame);
            }
        }
        finally
        {
            window.Close();
            // The shell detaches its pages from the shared language service here: restoring the
            // language afterwards must reach no closed window's bindings.
            vm.Dispose();
            LocalizationService.Instance.CurrentLanguage = previousLanguage;
        }
    }
}
