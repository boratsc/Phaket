using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Phaket.Services;
using Phaket.ViewModels;
using Phaket.Views;

namespace Phaket.Tests;

// PAK-150 (mockup 03): the package's mods are rows with an on/off switch that the profile keeps.
public class Pak150PackageModsTests
{
    [AvaloniaFact]
    public void A_switched_off_mod_stays_in_the_package_and_the_profile_remembers_it()
    {
        var root = Directory.CreateTempSubdirectory("phaket-pak150-mods-").FullName;
        var models = new List<ModsViewModel>();
        try
        {
            var game = new GameCatalogItem(GameDefinitions.LoadAll().Single(d => d.Slug == "among-us"), "", "");
            new ProfileStore(root).AddProfile("among-us", "Profil",
                [new ModEntry { Name = "Mod A", Version = "1" }, new ModEntry { Name = "Mod B", Version = "2" }]);
            var vm = new ModsViewModel(game, () => { }, root);
            models.Add(vm);
            Assert.NotEmpty(vm.Mods);
            int count = vm.Mods.Count;
            var window = new Window { Width = 1280, Height = 800, Content = new ModsView { DataContext = vm } };
            window.Show(); Dispatcher.UIThread.RunJobs();
            var toggle = window.GetVisualDescendants().OfType<ToggleSwitch>().First(t => t.DataContext == vm.Mods[0]);
            var name = vm.Mods[0].Name;
            Assert.True(toggle.IsChecked);
            toggle.IsChecked = false;
            Dispatcher.UIThread.RunJobs();
            Assert.False(vm.Mods[0].IsEnabled);
            Assert.Contains(string.Format(LocalizationService.Instance["Mods.Tab.InPackage"], count), vm.InPackageHeader);
            window.Close();

            var again = new ModsViewModel(game, () => { }, root);
            models.Add(again);
            Assert.Equal(count, again.Mods.Count);
            Assert.False(again.Mods.Single(m => m.Name == name).IsEnabled);
        }
        finally
        {
            // Each view model starts a catalog refresh that holds modcatalog.db open; Windows cannot
            // delete an open file, so the refresh is cancelled and drained before the cleanup.
            foreach (var model in models)
            {
                model.Dispose();
                var pending = model.Catalog.RefreshCommand.ExecutionTask;
                var deadline = DateTime.UtcNow.AddSeconds(30);
                while (pending is { IsCompleted: false } && DateTime.UtcNow < deadline) { Dispatcher.UIThread.RunJobs(); Thread.Sleep(10); }
            }
            Directory.Delete(root, true);
        }
    }
}
