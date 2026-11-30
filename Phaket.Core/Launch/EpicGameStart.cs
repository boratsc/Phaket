using Phaket.Core.Omrl;
using Phaket.Core.Platforms;

namespace Phaket.Core.Launch;

// What is started for an Epic game (PAK-163): on Windows the game file with the launcher's
// arguments; elsewhere a Windows game runs through umu-run (Proton outside Steam, as Heroic does)
// in its own Wine prefix inside Phaket's data, never the user's default one.
public sealed record GameStart(string Executable, string Arguments, IReadOnlyDictionary<string, string> Environment);

public static class EpicGameStart
{
    public static GameStart For(LegendaryLaunch launch, string hostOs, string winePrefix, string? umuRun, string? protonPath,
        IReadOnlyDictionary<string, string>? environment = null, IReadOnlyList<string>? extraArguments = null)
    {
        var env = new Dictionary<string, string>(environment ?? new Dictionary<string, string>(), StringComparer.Ordinal);
        IEnumerable<string> arguments = [.. launch.Arguments, .. extraArguments ?? []];
        if (hostOs == "windows") return new GameStart(launch.Executable, Quote(arguments), env);
        if (string.IsNullOrEmpty(umuRun)) throw new PhaketException("PROTON_RUNNER_MISSING");
        env["WINEPREFIX"] = winePrefix;
        env["GAMEID"] = "umu-0";
        // Without one, umu-run fetches its own Proton build; Steam's is preferred when installed.
        if (protonPath is not null) env["PROTONPATH"] = protonPath;
        return new GameStart(umuRun, Quote([launch.Executable, .. arguments]), env);
    }

    // The loader's launch requirements of the definition (e.g. the winhttp DLL override) for a
    // modded tree; vanilla passes none.
    public static (IReadOnlyDictionary<string, string> Environment, IReadOnlyList<string> Arguments) LoaderRequirements(
        GameDefinition game, string os, string packageRoot)
    {
        var provenance = new LaunchProvenance("definition", game.Slug, DateTimeOffset.UtcNow, "1", "definition");
        var plan = LaunchTranslator.Plan(BepInExLaunchStrategy.Create(game, os, LauncherKind.Legendary, packageRoot, provenance),
            LauncherKind.Legendary, new ExistingLaunchSettings(null, new Dictionary<string, string>()), null);
        var translation = plan.Translations.First(t => t.Launcher == LauncherKind.Legendary);
        return (translation.Environment, translation.Arguments);
    }

    public static string? FindOnPath(string name) =>
        (Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries)
            .Select(dir => Path.Combine(dir, name)).FirstOrDefault(File.Exists);

    // Steam's Proton: Experimental first (what Steam itself defaults to), else the last by name.
    public static string? FindProton(string home)
    {
        var candidates = new[] { Path.Combine(home, ".steam", "steam"), Path.Combine(home, ".local", "share", "Steam"),
                Path.Combine(home, ".var", "app", "com.valvesoftware.Steam", "data", "Steam") }
            .SelectMany(steam => Dirs(Path.Combine(steam, "steamapps", "common"), "Proton*").Concat(Dirs(Path.Combine(steam, "compatibilitytools.d"), "*")))
            .Where(dir => File.Exists(Path.Combine(dir, "proton")))
            .ToList();
        return candidates.FirstOrDefault(dir => Path.GetFileName(dir) == "Proton - Experimental")
            ?? candidates.OrderBy(dir => Path.GetFileName(dir), StringComparer.Ordinal).LastOrDefault();
    }

    private static IEnumerable<string> Dirs(string root, string pattern)
    {
        try { return Directory.Exists(root) ? Directory.GetDirectories(root, pattern) : []; }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return []; }
    }

    // One argument string for ProcessStartInfo.Arguments, split back the same way on every OS:
    // backslashes are literal except a run right before a quote (or the closing one), which doubles.
    internal static string Quote(IEnumerable<string> arguments) => string.Join(' ', arguments.Select(argument =>
    {
        var quoted = new System.Text.StringBuilder("\"");
        int slashes = 0;
        foreach (var c in argument)
        {
            if (c == '\\') { slashes++; continue; }
            quoted.Append('\\', c == '"' ? slashes * 2 + 1 : slashes).Append(c);
            slashes = 0;
        }
        return quoted.Append('\\', slashes * 2).Append('"').ToString();
    }));
}
