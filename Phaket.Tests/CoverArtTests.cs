using Avalonia;
using Avalonia.Headless.XUnit;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using Avalonia.Threading;
using Phaket.Core.Accounts;
using Phaket.Core.Platforms;
using Phaket.Services;
using Phaket.ViewModels;

namespace Phaket.Tests;

// PAK-150: owned games outside the catalog get box art from the Epic catalog / Steam CDN, cached on disk.
public class CoverArtTests
{
    private sealed class Account : IAccountService
    {
        public string Provider => "epic";
        public AccountInfo? Current { get; } = new("epic", "id", "name", null, DateTimeOffset.UtcNow);
        public event Action? AccountChanged { add { } remove { } }
        public Task<AccountInfo> LoginAsync(CancellationToken ct = default) => Task.FromResult(Current!);
        public Task LogoutAsync(CancellationToken ct = default) => Task.CompletedTask;
    }

    private static string Png(string dir, int width, int height)
    {
        var path = Path.Combine(dir, $"art-{width}x{height}.png");
        using var bitmap = new WriteableBitmap(new PixelSize(width, height), new Vector(96, 96), PixelFormat.Bgra8888, AlphaFormat.Premul);
        bitmap.Save(path, PngBitmapEncoderOptions.Default);
        return path;
    }

    [AvaloniaFact]
    public async Task An_owned_epic_game_shows_its_downloaded_box_art_decoded_small()
    {
        var dir = Directory.CreateTempSubdirectory("phaket-art-").FullName;
        var fetch = LibraryViewModel.FetchArt;
        try
        {
            var tall = Png(dir, 1200, 1600);
            var asked = new List<string>();
            LibraryViewModel.FetchArt = (url, _) => { asked.Add(url); return Task.FromResult<string?>(tall); };
            var game = new OwnedEpicGame("Stellula", "ns", "c1", "Farming Simulator 19", true, "library", "https://cdn1.epicgames.com/tall.jpg", "https://cdn1.epicgames.com/wide.jpg");
            var vm = new LibraryViewModel(_ => { }, new Account(), null, _ => Task.FromResult<IReadOnlyList<OwnedEpicGame>>([game]), () => []);
            await vm.ScanCommand.ExecuteAsync(null);
            Dispatcher.UIThread.RunJobs();
            var item = Assert.Single(vm.Games, g => g.Title == "Farming Simulator 19");
            Assert.True(item.HasCover);
            Assert.Equal(tall, item.Cover);
            Assert.Equal(["https://cdn1.epicgames.com/tall.jpg", "https://cdn1.epicgames.com/wide.jpg"], asked);
            var bitmap = Assert.IsAssignableFrom<Bitmap>(AssetImageConverter.Instance.Convert(item.Cover, typeof(object), null, System.Globalization.CultureInfo.InvariantCulture));
            Assert.Equal(400, bitmap.PixelSize.Width);
        }
        finally { LibraryViewModel.FetchArt = fetch; Directory.Delete(dir, true); }
    }

    [Fact]
    public async Task The_cache_downloads_once_and_only_from_known_image_hosts()
    {
        var dir = Directory.CreateTempSubdirectory("phaket-covers-").FullName;
        var (oldDir, oldDownload) = (CoverCache.Directory, CoverCache.Download);
        try
        {
            int calls = 0;
            CoverCache.Directory = dir;
            CoverCache.Download = (uri, _) => { calls++; return Task.FromResult<byte[]?>(uri.AbsolutePath.Contains("missing") ? null : [1, 2, 3]); };
            var ct = TestContext.Current.CancellationToken;
            Assert.Null(await CoverCache.GetAsync("https://evil.example/cover.jpg", ct));
            Assert.Null(await CoverCache.GetAsync("http://cdn1.epicgames.com/cover.jpg", ct));
            Assert.Equal(0, calls);
            var first = await CoverCache.GetAsync("https://cdn1.epicgames.com/cover.jpg", ct);
            var second = await CoverCache.GetAsync("https://cdn1.epicgames.com/cover.jpg", ct);
            Assert.NotNull(first);
            Assert.Equal(first, second);
            Assert.Equal([1, 2, 3], await File.ReadAllBytesAsync(first!, ct));
            Assert.Null(await CoverCache.GetAsync("https://shared.steamstatic.com/missing.jpg", ct));
            Assert.Null(await CoverCache.GetAsync("https://shared.steamstatic.com/missing.jpg", ct));
            Assert.Equal(2, calls);
        }
        finally { (CoverCache.Directory, CoverCache.Download) = (oldDir, oldDownload); Directory.Delete(dir, true); }
    }

    [AvaloniaFact]
    public async Task One_steam_game_reported_twice_is_one_tile_and_a_rescan_adds_none()
    {
        var fetch = LibraryViewModel.FetchArt;
        try
        {
            LibraryViewModel.FetchArt = (_, _) => Task.FromResult<string?>(null);
            var balatro = new OwnedSteamGame("2379780", "Balatro", null, null, "local", false);
            var vm = new LibraryViewModel(_ => { }, new Account(), null, _ => Task.FromResult<IReadOnlyList<OwnedEpicGame>>([]), () => [],
                new Account(), _ => Task.FromResult<IReadOnlyList<OwnedSteamGame>>([balatro, balatro]), () => []);
            await vm.ScanCommand.ExecuteAsync(null);
            await vm.ScanCommand.ExecuteAsync(null);
            Assert.Single(vm.Games, g => g.Title == "Balatro");
            Assert.Single(vm.AllGames, g => g.Title == "Balatro");
        }
        finally { LibraryViewModel.FetchArt = fetch; }
    }
}
