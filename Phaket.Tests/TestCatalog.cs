using Phaket.Core.Catalog;
using Phaket.Services;

namespace Phaket.Tests;

// A catalog row a profile mod can resolve to (PAK-155: profiles publish catalog items).
internal static class TestCatalog
{
    public const string ModAId = "11111111-1111-4111-8111-111111111111";

    public static void Seed(string appDataRoot, string gameId = "among-us", string fullName = "Owner-Mod_A", string name = "Mod A",
        string id = ModAId)
    {
        Directory.CreateDirectory(appDataRoot);
        using var store = new ModCatalogStore(ModCatalogStore.PathForEndpoint(appDataRoot, new Uri(CatalogSettings.Load(CatalogSettings.SettingsFile(appDataRoot)))));
        var version = new ThunderstoreVersion("1.2", fullName + "-1.2", "https://example.test/mod.zip", 1, DateTimeOffset.UnixEpoch, []);
        store.Apply(gameId, [new ThunderstoreMod(id, gameId, "Owner", name, fullName, "", "Owner", "https://example.test", null, false,
            DateTimeOffset.UnixEpoch, version)], [], 1);
    }
}

// Records what a package publication sent, like the package service would receive it.
internal sealed class RecordingPublisher : IModpackPublisher
{
    private readonly Dictionary<string, int> versions = new(StringComparer.Ordinal);
    public List<(ModpackDefinition Pack, string Slug, bool CreateNew)> Requests { get; } = [];
    public Exception? Failure { get; set; }

    public Task<ModpackPublishResult> PublishAsync(ModpackDefinition package, string slug, bool createNew = true,
        CancellationToken cancellationToken = default)
    {
        Requests.Add((package, slug, createNew));
        if (Failure is not null) return Task.FromException<ModpackPublishResult>(Failure);
        if (createNew)
        {
            if (versions.ContainsKey(slug)) return Task.FromException<ModpackPublishResult>(new ModpackPublishException(409, "PACKAGE_SLUG_TAKEN"));
            versions[slug] = 1;
        }
        else if (versions.TryGetValue(slug, out int stored)) versions[slug] = ++stored;
        else return Task.FromException<ModpackPublishResult>(new ModpackPublishException(404, "NOT_FOUND"));
        return Task.FromResult(new ModpackPublishResult(slug, versions[slug]));
    }

    public Task WithdrawAsync(string slug, CancellationToken cancellationToken = default) => Task.CompletedTask;
}
