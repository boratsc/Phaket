using Phaket.Core.Launch;
using Phaket.Core.Omrl;
using Phaket.Core.Platforms;
using Xunit;

namespace Phaket.Core.Tests;

// PAK-163: starting an Epic game (vanilla or package) with the launcher's exchange-code arguments.
public sealed class EpicLaunchTests
{
    private static readonly string Root = Path.GetFullPath("/games/among-us");

    [Fact]
    public void Launch_json_gives_the_game_file_and_all_arguments_in_order()
    {
        var json = "[cli] INFO: x\n" + """{"game_parameters":["-a"],"game_executable":"Among Us.exe","egl_parameters":["-AUTH_TYPE=exchangecode","-AUTH_PASSWORD=c0de"],"user_parameters":["-u"]}""";
        var launch = ToolLaunch(json);
        Assert.Equal(Path.Combine(Root, "Among Us.exe"), launch.Executable);
        Assert.Equal(["-a", "-AUTH_TYPE=exchangecode", "-AUTH_PASSWORD=c0de", "-u"], launch.Arguments);
    }

    [Fact]
    public void Launch_json_outside_the_tree_or_unreadable_is_refused()
    {
        Assert.Throws<PhaketException>(() => ToolLaunch("""{"game_executable":"../evil.exe"}"""));
        Assert.Throws<PhaketException>(() => ToolLaunch("not json"));
    }

    private static LegendaryLaunch ToolLaunch(string json) => LegendaryInstallAdapter.ParseLaunch(json, Root);

    [Fact]
    public void Windows_starts_the_game_file_directly_and_linux_goes_through_umu_in_its_own_prefix()
    {
        var launch = new LegendaryLaunch("/g/Among Us.exe", "/g", ["-AUTH_PASSWORD=a\"b"]);
        var win = EpicGameStart.For(launch, "windows", "/p", null, null);
        Assert.Equal("/g/Among Us.exe", win.Executable);
        Assert.Equal("\"-AUTH_PASSWORD=a\\\"b\"", win.Arguments);
        var linux = EpicGameStart.For(launch, "linux", "/p", "/usr/bin/umu-run", "/steam/Proton", new Dictionary<string, string> { ["WINEDLLOVERRIDES"] = "winhttp=n,b" });
        Assert.Equal("/usr/bin/umu-run", linux.Executable);
        Assert.StartsWith("\"/g/Among Us.exe\" ", linux.Arguments);
        Assert.Equal("/p", linux.Environment["WINEPREFIX"]);
        Assert.Equal("/steam/Proton", linux.Environment["PROTONPATH"]);
        Assert.Equal("winhttp=n,b", linux.Environment["WINEDLLOVERRIDES"]);
        Assert.Throws<PhaketException>(() => EpicGameStart.For(launch, "linux", "/p", null, null));
    }

    [Fact]
    public void Quote_keeps_backslashes_before_a_closing_quote_literal()
    {
        Assert.Equal("\"C:\\dir\\\\\" \"a b\"", EpicGameStart.Quote(["C:\\dir\\", "a b"]));
    }

    [Fact]
    public void Modded_start_takes_the_loader_override_from_the_definition()
    {
        var game = GameDefinitionLoader.LoadShipped().Single(g => g.Slug == "among-us");
        var (env, args) = EpicGameStart.LoaderRequirements(game, "linux", "/pkg");
        Assert.Equal("winhttp=n,b", env["WINEDLLOVERRIDES"]);
        Assert.Empty(args);
    }

    [Fact]
    public void Proton_is_found_in_steam_and_Experimental_wins()
    {
        var home = Path.Combine(Path.GetTempPath(), "phaket-proton-" + Guid.NewGuid().ToString("N"));
        try
        {
            foreach (var name in new[] { "Proton 9.0", "Proton - Experimental" })
            {
                var dir = Path.Combine(home, ".steam", "steam", "steamapps", "common", name);
                Directory.CreateDirectory(dir);
                File.WriteAllText(Path.Combine(dir, "proton"), "");
            }
            Assert.Equal(Path.Combine(home, ".steam", "steam", "steamapps", "common", "Proton - Experimental"), EpicGameStart.FindProton(home));
            Assert.Null(EpicGameStart.FindProton(Path.Combine(home, "none")));
        }
        finally { Directory.Delete(home, true); }
    }

    private sealed class FakeRunner(Func<IReadOnlyList<string>, (int Exit, string[] Lines)> run) : IProcessRunner
    {
        public List<string> ConfigSeen { get; } = [];
        public Task<int> RunAsync(string executable, IReadOnlyList<string> arguments, IDictionary<string, string?> environment,
            Action<string> output, CancellationToken cancellationToken)
        {
            ConfigSeen.Add(environment["LEGENDARY_CONFIG_PATH"]!);
            var (exit, lines) = run(arguments);
            foreach (var line in lines) output(line);
            return Task.FromResult(exit);
        }
    }

    [Fact]
    public async Task Launch_preparation_removes_its_token_config_on_success_and_failure_and_never_leaks_tokens()
    {
        var temp = Path.Combine(Path.GetTempPath(), "phaket-epiclaunch-" + Guid.NewGuid().ToString("N"));
        var configRoot = Path.Combine(temp, "legendary-config");
        var binary = Path.Combine(temp, "legendary");
        Directory.CreateDirectory(temp); File.WriteAllText(binary, "");
        var tokens = new LegendaryTokens("ACCESS-SECRET", "REFRESH-SECRET", DateTimeOffset.UtcNow.AddHours(1), "id", "name");
        var tree = Path.Combine(temp, "game"); Directory.CreateDirectory(tree);
        try
        {
            var ok = new FakeRunner(a => a[0] == "launch"
                ? (0, ["""{"game_executable":"g.exe","egl_parameters":["-AUTH_PASSWORD=once"]}"""]) : (0, []));
            var launch = await new LegendaryInstallAdapter(_ => Task.FromResult(tokens), ok, configRoot, binary).PrepareLaunchAsync("app", tree);
            Assert.Equal(["-AUTH_PASSWORD=once"], launch.Arguments);
            Assert.Empty(Directory.GetDirectories(configRoot));

            var failing = new FakeRunner(a => (1, ["bad ACCESS-SECRET and REFRESH-SECRET"]));
            var e = await Assert.ThrowsAsync<PhaketException>(() =>
                new LegendaryInstallAdapter(_ => Task.FromResult(tokens), failing, configRoot, binary).PrepareLaunchAsync("app", tree));
            Assert.DoesNotContain("SECRET", e.ToString());
            Assert.Empty(Directory.GetDirectories(configRoot));
            await Assert.ThrowsAsync<PhaketException>(() =>
                new LegendaryInstallAdapter(_ => Task.FromResult(tokens), ok, configRoot, binary).PrepareLaunchAsync("a b", tree));
        }
        finally { Directory.Delete(temp, true); }
    }
}
