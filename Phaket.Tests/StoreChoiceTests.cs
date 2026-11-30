using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Phaket.Services;
using Phaket.ViewModels;
using Phaket.Views;

namespace Phaket.Tests;

// PAK-150: a game owned on Steam and Epic (Among Us) is one tile with a store choice.
public class StoreChoiceTests
{
    private static GameCatalogItem AmongUs() =>
        new(GameDefinitions.LoadAll().Single(d => d.Slug == "among-us"), "", "") { SteamOwned = true, EpicOwned = true };

    [Fact]
    public void The_chosen_store_decides_which_install_or_play_is_offered()
    {
        var game = AmongUs();
        Assert.True(game.HasStoreChoice);
        Assert.Equal("steam", game.ChosenStore);
        Assert.True(game.ShowInstallSteam); Assert.False(game.ShowInstallEpic); Assert.False(game.ShowPlay);

        game.ChooseStoreCommand.Execute("epic");
        Assert.True(game.IsEpicChosen);
        Assert.False(game.ShowInstallSteam); Assert.True(game.ShowInstallEpic);

        var epicCopy = Directory.CreateTempSubdirectory("phaket-epic-copy-").FullName;
        try
        {
            game.EpicInstallPath = epicCopy;
            Assert.True(game.ShowPlay);
            Assert.False(game.ShowInstallEpic);
            Assert.Equal("epic", game.SelectedInstallation?.Store);
            game.ChooseStoreCommand.Execute("steam");
            Assert.False(game.ShowPlay); // Steam copy not installed: offer its install instead
            Assert.True(game.ShowInstallSteam);
        }
        finally { Directory.Delete(epicCopy, true); }
    }

    [Fact]
    public void A_game_from_one_store_has_no_choice()
    {
        var game = new GameCatalogItem(GameDefinitions.LoadAll().Single(d => d.Slug == "among-us"), "", "") { EpicOwned = true };
        Assert.False(game.HasStoreChoice);
        Assert.True(game.ShowInstallEpic);
        Assert.Equal(game.CanOpenGame, game.ShowPlay);
    }

    [AvaloniaFact]
    public void The_hero_shows_both_stores_and_switches_on_click()
    {
        var language = LocalizationService.Instance.CurrentLanguage;
        try
        {
            foreach (var locale in new[] { "pl-PL", "en" })
            {
                LocalizationService.Instance.CurrentLanguage = locale;
                Assert.NotEqual("Library.StoreChoice", LocalizationService.Instance["Library.StoreChoice"]);
            }
            var vm = new LibraryViewModel(_ => { });
            var game = AmongUs();
            vm.SelectedGame = game;
            var window = new Window { Width = 1280, Height = 800, Content = new LibraryView { DataContext = vm } };
            window.Show(); Dispatcher.UIThread.RunJobs();
            var buttons = window.GetVisualDescendants().OfType<Button>().ToArray();
            var epic = buttons.Single(b => Avalonia.Automation.AutomationProperties.GetAutomationId(b) == "library.store.epic");
            Assert.True(epic.IsEffectivelyVisible);
            epic.Command!.Execute(epic.CommandParameter);
            Dispatcher.UIThread.RunJobs();
            Assert.True(game.IsEpicChosen);
            Assert.Contains("active", epic.Classes);
            RenderArtifacts.Save(window, "38-library-store-choice");
            window.Close();
        }
        finally { LocalizationService.Instance.CurrentLanguage = language; }
    }
}
