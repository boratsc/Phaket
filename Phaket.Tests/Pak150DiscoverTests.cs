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

// PAK-150 (mockup 09): Discover shows package cards with the game's art and community cards
// with their letters, members and package; both rendered in both languages.
public class Pak150DiscoverTests
{
    private sealed class Packages : IModpackApiClient
    {
        public Task<ModpackSearchPage> SearchAsync(string gameId, string? query, string? cursor = null, CancellationToken cancellationToken = default) =>
            Task.FromResult(new ModpackSearchPage(
            [
                new ModpackDefinition { Id = "tou", Slug = "tou", Name = "Town of Us Mira", Author = "Mira", GameId = gameId, Version = "1", Description = "Nowe role i zadania." },
                new ModpackDefinition { Id = "sub", Slug = "sub", Name = "Submerged", Author = "SubmergedAmongUs", GameId = gameId, Version = "1", Description = "Podwodna mapa." },
            ], null));
        public Task<ModpackDefinition?> GetAsync(string slug, CancellationToken cancellationToken = default) => Task.FromResult<ModpackDefinition?>(null);
    }

    private sealed class Communities : ICommunitiesApiClient
    {
        public bool IsDemoMode => false;
        public Task<CommunityPage> ListAsync(string? query = null, string? cursor = null, CancellationToken cancellationToken = default) =>
            Task.FromResult(new CommunityPage(
            [
                new CommunitySummary("oz", "Oddział Zamknięty", "Kameralny serwer do Among Us", CommunityAccessModes.Public, "tou", 340, false),
                new CommunitySummary("wiki", "Wikingowie PL", "Wspólne wyprawy co piątek", CommunityAccessModes.Password, null, 128, false),
            ], null));
        public Task<CommunityDetails?> GetAsync(string slug, CancellationToken cancellationToken = default) => Task.FromResult<CommunityDetails?>(null);
        public Task<CommunitySummary> CreateAsync(CreateCommunityRequest request, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<CommunitySummary> JoinAsync(string slug, string accessMode, string? password, string? inviteCode, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task LeaveAsync(string slug, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task<IReadOnlyList<CommunityMessage>> GetMessagesAsync(string slug, string channelId, long after = 0, int limit = 50, CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<CommunityMessage>>([]);
        public Task<CommunityMessage?> SendMessageAsync(string slug, string channelId, string content, CancellationToken cancellationToken = default) =>
            Task.FromResult<CommunityMessage?>(null);
    }

    [AvaloniaTheory]
    [InlineData("pl-PL")]
    [InlineData("en")]
    public async Task Discover_renders_package_and_community_cards(string language)
    {
        var previous = LocalizationService.Instance.CurrentLanguage;
        LocalizationService.Instance.CurrentLanguage = language;
        var game = new GameCatalogItem(GameDefinitions.LoadAll().Single(d => d.Slug == "among-us"),
            "avares://Phaket/Assets/games/among-us.png", "avares://Phaket/Assets/games/among-us-hero.png");
        var vm = new DiscoverViewModel(game, new Packages(), new Communities());
        try
        {
            await vm.RefreshCommand.ExecuteAsync(null);
            var window = new Window { Width = 1280, Height = 800, Content = new ScrollViewer { Content = new DiscoverView { DataContext = vm } } };
            window.Show(); Dispatcher.UIThread.RunJobs();
            Assert.Equal(2, vm.Packages.Count);
            Assert.Contains(window.GetVisualDescendants().OfType<TextBlock>(), t => t.IsEffectivelyVisible && t.Text == "Town of Us Mira");
            Save(window, $"83-discover-packages-{language}");

            vm.ShowCommunitiesTabCommand.Execute(null);
            await vm.RefreshCommand.ExecuteAsync(null);
            Dispatcher.UIThread.RunJobs();
            Assert.Equal("OZ", vm.Communities[0].Initials);
            Assert.Contains(window.GetVisualDescendants().OfType<TextBlock>(), t => t.IsEffectivelyVisible && t.Text == "OZ");
            Save(window, $"84-discover-communities-{language}");
            window.Close();
        }
        finally
        {
            vm.Dispose();
            LocalizationService.Instance.CurrentLanguage = previous;
        }
    }

    private static void Save(Window window, string name)
    {
        Directory.CreateDirectory(RenderArtifacts.Directory);
        using var frame = window.CaptureRenderedFrame();
        frame!.Save(RenderArtifacts.Path(name + ".png"), PngBitmapEncoderOptions.Default);
    }
}
