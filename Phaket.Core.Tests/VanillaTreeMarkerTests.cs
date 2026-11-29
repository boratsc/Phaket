using Phaket.Core.Execution;

namespace Phaket.Core.Tests;

// PAK-146 review: the hash proves the tree is what the marker claims; the marker proves WHICH
// build that is. Both must agree, so a hash-consistent tree whose marker names another store,
// version or manifest is not this build's entry.
public sealed class VanillaTreeMarkerTests : IDisposable
{
    private readonly string root = Directory.CreateTempSubdirectory("pak146-vanillatree-").FullName;

    public void Dispose()
    {
        if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
    }

    private string Entry(string store, string version, string? manifestId, string content = "vanilla")
    {
        var directory = Path.Combine(root, Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        File.WriteAllText(Path.Combine(directory, "Among Us.exe"), content);
        VanillaCache.WriteMarker(directory, new VanillaCacheMarker(store, version, manifestId, "test", DateTimeOffset.UtcNow));
        // The marker records the tree hash; without it verify the trust anchor (PAK-100).
        Assert.NotNull(VanillaCache.ReadTreeHash(directory));
        return directory;
    }

    [Fact]
    public void Matching_marker_and_hash_is_trusted()
    {
        var entry = Entry("steam", "2026.8.18", "1");

        Assert.NotNull(VanillaTree.Verify(entry, "steam", "2026.8.18", "1"));
        // The manifest is only compared when the caller names one: without it the entry is still
        // the one for this store and version.
        Assert.NotNull(VanillaTree.Verify(entry, "steam", "2026.8.18"));
    }

    [Fact]
    public void Different_version_with_a_valid_hash_is_not_trusted()
    {
        var entry = Entry("steam", "2026.9.29", "1");

        Assert.Null(VanillaTree.Verify(entry, "steam", "2026.8.18"));
    }

    [Fact]
    public void Different_store_with_a_valid_hash_is_not_trusted()
    {
        var entry = Entry("epic", "2026.8.18", "1");

        Assert.Null(VanillaTree.Verify(entry, "steam", "2026.8.18"));
    }

    [Fact]
    public void Different_manifest_with_a_valid_hash_is_not_trusted()
    {
        var entry = Entry("steam", "2026.8.18", "2");

        Assert.Null(VanillaTree.Verify(entry, "steam", "2026.8.18", "1"));
    }

    [Fact]
    public void A_changed_tree_is_not_trusted_even_with_a_matching_marker()
    {
        var entry = Entry("steam", "2026.8.18", "1");
        File.WriteAllText(Path.Combine(entry, "Among Us.exe"), "tampered");

        Assert.Null(VanillaTree.Verify(entry, "steam", "2026.8.18", "1"));
    }
}