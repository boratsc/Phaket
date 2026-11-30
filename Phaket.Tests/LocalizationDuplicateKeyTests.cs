using System.Reflection;
using System.Text.Json;

namespace Phaket.Tests;

// PAK-148: "Duplicate localization Profiles" at start came from a key living in both the main
// catalog and a satellite file; every key must have exactly one home per locale.
public sealed class LocalizationDuplicateKeyTests
{
    [Fact]
    public void No_localization_key_is_defined_in_two_resources_of_one_locale()
    {
        var assembly = typeof(Phaket.Services.LocalizationService).Assembly;
        const string prefix = "Phaket.Assets.i18n.";
        var duplicates = new List<string>();
        var owners = new Dictionary<string, string>();
        foreach (var name in assembly.GetManifestResourceNames().Where(n => n.StartsWith(prefix) && n.EndsWith(".json")))
        {
            var path = name[prefix.Length..^".json".Length];
            var locale = path.Contains(".d.") ? path[..path.IndexOf(".d.", StringComparison.Ordinal)] : path;
            using var stream = assembly.GetManifestResourceStream(name)!;
            foreach (var key in JsonSerializer.Deserialize<Dictionary<string, string>>(stream)!.Keys)
                if (!owners.TryAdd(locale + "|" + key, name)) duplicates.Add($"{locale}: {key} in {owners[locale + "|" + key]} and {name}");
        }
        Assert.Empty(duplicates);
    }
}
