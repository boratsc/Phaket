using Phaket.Core.Omrl;
using Phaket.Core.Platforms;

namespace Phaket.Core.Tests;

public class SteamLibraryServiceTests
{
    [Fact]
    public async Task IncludesDepotDownloaderRegistryInstallation()
    {
        var home = Directory.CreateTempSubdirectory("phaket-steam-library-").FullName;
        var dataRoot = Path.Combine(home, "data");
        Directory.CreateDirectory(dataRoot);
        try
        {
            File.WriteAllText(Path.Combine(dataRoot, "steam-installs.json"), "[{\"AppId\":\"12345\",\"TargetPath\":\"/games/Test Game\",\"Executable\":\"game.exe\",\"InstalledAt\":\"2024-01-01T00:00:00Z\"}]");
            var definitions = new[] { new GameDefinition("test-game", [], new Dictionary<string, string> { ["steam"] = "12345" }) };
            var service = new SteamLibraryService("76561198000000000", definitions, dataRoot: dataRoot, userProfile: home);
            var game = Assert.Single(await service.GetOwnedGamesAsync(TestContext.Current.CancellationToken));
            Assert.Equal("12345", game.AppId);
            Assert.Equal("test-game", game.Definition!.Slug);
        }
        finally { Directory.Delete(home, recursive: true); }
    }

    [Fact]
    public void WindowsRootsUseIsolatedProfileAndLinuxRootsRemainAvailable()
    {
        if (!OperatingSystem.IsWindows()) Assert.Skip("Windows test isolation is only enabled on Windows.");
        var home = Path.Combine(Path.GetTempPath(), "phaket-fixture-profile");
        var windowsRoot = Assert.Single(SteamAdapter.DefaultSteamRoots("windows", home));
        Assert.Equal(Path.Combine(home, "phaket-test-steam"), windowsRoot);
        Assert.DoesNotContain("Program Files", windowsRoot, StringComparison.OrdinalIgnoreCase);
        Assert.Contains(Path.Combine(home, ".local", "share", "Steam"), SteamAdapter.DefaultSteamRoots("linux", home));
    }

    [Fact]
    public async Task MissingApiKeyDoesNotBlockOfflineLibrary()
    {
        // The fixture is a native Linux Steam layout; Windows detection reads Program Files.
        if (!OperatingSystem.IsLinux()) Assert.Skip("This test requires Linux-specific paths or behavior.");
        var home = Directory.CreateTempSubdirectory("phaket-steam-library-").FullName;
        try
        {
            var steamapps = Path.Combine(home, ".local", "share", "Steam", "steamapps");
            Directory.CreateDirectory(Path.Combine(steamapps, "common", "Among Us"));
            File.WriteAllText(Path.Combine(steamapps, "appmanifest_945360.acf"), "\"AppState\" { \"appid\" \"945360\" \"name\" \"Among Us\" \"buildid\" \"123\" \"installdir\" \"Among Us\" }");
            var definitions = new[] { new GameDefinition("among-us", [], new Dictionary<string, string> { ["steam"] = "945360" }) };
            var service = new SteamLibraryService("76561198000000000", definitions, dataRoot: Path.Combine(home, "data"), userProfile: home);

            var game = Assert.Single(await service.GetOwnedGamesAsync(TestContext.Current.CancellationToken));
            Assert.Equal("945360", game.AppId);
            Assert.Equal("among-us", game.Definition!.Slug);
            Assert.Equal("local", game.Source);
        }
        finally { Directory.Delete(home, recursive: true); }
    }

    // PAK-150 regression (real PC): ~/.steam/steam and ~/.steam/root link to ~/.local/share/Steam,
    // so every app came 3-5 times, and Proton / Steam Linux Runtime / redistributables were listed as games.
    [Fact]
    public async Task Linked_steam_roots_are_read_once_and_steam_tools_are_not_games()
    {
        if (!OperatingSystem.IsLinux()) Assert.Skip("This test requires Linux-specific paths or behavior.");
        var home = Directory.CreateTempSubdirectory("phaket-steam-library-").FullName;
        try
        {
            var steam = Path.Combine(home, ".local", "share", "Steam");
            var steamapps = Path.Combine(steam, "steamapps");
            void App(string id, string name, string dir, bool tool = false)
            {
                Directory.CreateDirectory(Path.Combine(steamapps, "common", dir));
                if (tool) File.WriteAllText(Path.Combine(steamapps, "common", dir, "toolmanifest.vdf"), "\"manifest\" { }");
                File.WriteAllText(Path.Combine(steamapps, $"appmanifest_{id}.acf"), $"\"AppState\" {{ \"appid\" \"{id}\" \"name\" \"{name}\" \"buildid\" \"1\" \"installdir\" \"{dir}\" }}");
            }
            App("2379780", "Balatro", "Balatro");
            App("1493710", "Proton Experimental", "Proton - Experimental", tool: true);
            App("1391110", "Steam Linux Runtime 2.0 (soldier)", "SteamLinuxRuntime_soldier", tool: true);
            App("228980", "Steamworks Common Redistributables", "Steamworks Shared");
            Directory.CreateDirectory(Path.Combine(home, ".steam"));
            File.CreateSymbolicLink(Path.Combine(home, ".steam", "steam"), steam);
            File.CreateSymbolicLink(Path.Combine(home, ".steam", "root"), steam + "/");
            var service = new SteamLibraryService("76561198000000000", [], dataRoot: Path.Combine(home, "data"), userProfile: home);

            var game = Assert.Single(await service.GetOwnedGamesAsync(TestContext.Current.CancellationToken));
            Assert.Equal("Balatro", game.Name);
            Assert.Equal(4, new SteamAdapter([]).DetectInstallations("linux", home).Count);
        }
        finally { Directory.Delete(home, recursive: true); }
    }
}
