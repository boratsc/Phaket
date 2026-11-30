using System.Text.RegularExpressions;

namespace Phaket.Core.Tests;

// PAK-157: the game definitions (definitions/games/*.yaml) are the one source of game slugs,
// store ids, depots and loaders. Product code that names a game itself fails here.
public sealed class Pak157NoGameLiteralsTests
{
    private static readonly string[] Forbidden =
    [
        "\"among-us\"", "\"valheim\"", "945360", "945361", "892970", "892971",
        "963137e4c29d4c79a81323b8fab03a40", "729a86a5146640a2ace9e8c595414c56",
    ];

    [Fact]
    public void Product_code_names_no_game_outside_the_definitions()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "Phaket.slnx"))) dir = dir.Parent;
        if (dir is null) return; // not run from the repository (packaged tests): nothing to scan
        var offenders = new List<string>();
        foreach (var project in new[] { "Phaket", "Phaket.Core" })
            foreach (var file in Directory.EnumerateFiles(Path.Combine(dir.FullName, project), "*.cs", SearchOption.AllDirectories)
                         .Where(f => !f.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}")
                             && !f.Contains($"{Path.DirectorySeparatorChar}bin{Path.DirectorySeparatorChar}")))
            {
                var lines = File.ReadAllLines(file);
                for (int i = 0; i < lines.Length; i++)
                {
                    var code = Regex.Replace(lines[i], @"//.*$", ""); // comments may explain with an example
                    foreach (var literal in Forbidden.Where(code.Contains))
                        offenders.Add($"{Path.GetRelativePath(dir.FullName, file)}:{i + 1}: {literal}");
                }
            }
        Assert.True(offenders.Count == 0, "Game literals outside the definitions:\n" + string.Join('\n', offenders));
    }
}
