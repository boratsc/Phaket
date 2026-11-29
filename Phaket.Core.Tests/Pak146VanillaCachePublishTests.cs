using Phaket.Core.Execution;

namespace Phaket.Core.Tests;

// PAK-146 review: the executor's cache publication is fail-closed. An existing entry (whatever
// its state) survives byte-identical, nothing is written outside the cache root through a link,
// and the caller is told the fetch did not land instead of trusting a tree it never published.
public sealed class Pak146VanillaCachePublishTests : IDisposable
{
    private readonly string root = Directory.CreateTempSubdirectory("pak146-publish-").FullName;

    public void Dispose()
    {
        if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
    }

    private string Cache => Path.Combine(root, "cache");

    private string Key(params string[] segments)
    {
        var key = Cache;
        foreach (var segment in segments) key = Path.Combine(key, segment);
        return key;
    }

    // A staged fetch: one game file, so the tree is not empty. Static like the helpers below, so
    // the cache root reachable from here is the temp root itself.
    private static string Staged(string name = "fetched")
    {
        var staging = Path.Combine(Path.GetTempPath(), "pak146-staged-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(Path.Combine(staging, "Among Us_Data"));
        File.WriteAllText(Path.Combine(staging, "Among Us.exe"), name);
        File.WriteAllText(Path.Combine(staging, "Among Us_Data", "sharedassets0.assets"), "assets");
        return staging;
    }

    private static Dictionary<string, string> Snapshot(string path)
    {
        var files = new Dictionary<string, string>(StringComparer.Ordinal);
        // A file where a directory is expected (the "damaged entry" case) would loop forever.
        if (!Directory.Exists(path)) return files;
        foreach (var file in Directory.GetFiles(path, "*", SearchOption.AllDirectories))
            files[Path.GetRelativePath(path, file).Replace('\\', '/')] =
                Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(File.ReadAllBytes(file)));
        return files;
    }

    private static void AssertUnchanged(Dictionary<string, string> before, string path) =>
        Assert.Equal(before, Snapshot(path));

    [Fact]
    public void EmptyKeyIsPublished()
    {
        var key = Key("among-us", "steam", "2026.8.18");
        Directory.CreateDirectory(Path.GetDirectoryName(key)!);

        Assert.True(VanillaCachePublish.TryPublish(Staged(), key, Cache));
        Assert.Equal("fetched", File.ReadAllText(Path.Combine(key, "Among Us.exe")));
    }

    // Every "entry already there" shape: trusted, corrupt, empty, a damaged file where the
    // directory should be. All are kept byte-identical and the fetched tree stays put.
    [Theory]
    [InlineData("trusted")]
    [InlineData("corrupt")]
    [InlineData("empty")]
    [InlineData("file")]
    public void ExistingEntryIsNeverReplaced(string state)
    {
        var key = Key("among-us", "steam", "2026.8.18");
        Directory.CreateDirectory(Path.GetDirectoryName(key)!);
        if (state == "file")
        {
            File.WriteAllText(key, "an earlier entry that was not a directory");
        }
        else if (state != "empty")
        {
            Directory.CreateDirectory(Path.Combine(key, "Among Us_Data"));
            File.WriteAllText(Path.Combine(key, "Among Us.exe"), state == "trusted" ? "vanilla" : "tampered");
            VanillaCache.WriteMarker(key, new VanillaCacheMarker("steam", "2026.8.18", null, "test", DateTimeOffset.UtcNow));
            if (state == "corrupt") File.WriteAllText(Path.Combine(key, "Among Us.exe"), "tampered-again");
        }
        else
        {
            Directory.CreateDirectory(key);
        }
        var before = Snapshot(key);
        var staging = Staged();

        Assert.False(VanillaCachePublish.TryPublish(staging, key, Cache));

        AssertUnchanged(before, key);
        Assert.True(Directory.Exists(staging)); // the caller still owns its fetch
    }

    // The destructive shape the review found: the key is a link to a directory outside the cache
    // (e.g. the user's game). Deleting "the key" recursively would delete that tree's content.
    [Fact]
    public void LinkedKeyOutsideTheCacheIsRefusedAndTheTargetKept()
    {
        var outside = Directory.CreateDirectory(Path.Combine(root, "outside")).FullName;
        File.WriteAllText(Path.Combine(outside, "user-save.dat"), "the user's own file");
        var key = Key("among-us", "steam", "2026.8.18");
        Directory.CreateDirectory(Path.GetDirectoryName(key)!);
        if (!TryLink(key, outside)) return;
        var before = Snapshot(outside);

        Assert.False(VanillaCachePublish.TryPublish(Staged(), key, Cache));

        AssertUnchanged(before, outside);
        Assert.Equal("the user's own file", File.ReadAllText(Path.Combine(outside, "user-save.dat")));
        Assert.True(Directory.Exists(key));
    }

    // A linked component ABOVE the key would let the rename land outside the root, where later
    // reads, the tree hash and the marker would all have to leave the cache to follow it.
    [Fact]
    public void LinkedParentAboveTheKeyIsRefused()
    {
        var outside = Directory.CreateDirectory(Path.Combine(root, "outside", "steam")).FullName;
        var game = Key("among-us");
        Directory.CreateDirectory(game);
        if (!TryLink(Path.Combine(game, "steam"), outside)) return;
        var key = Key("among-us", "steam", "2026.8.18");
        var before = Snapshot(Path.Combine(root, "outside"));

        Assert.False(VanillaCachePublish.TryPublish(Staged(), key, Cache));

        AssertUnchanged(before, Path.Combine(root, "outside"));
        Assert.False(Directory.Exists(key));
    }

    // The key resolves outside the root once links are followed, even though its lexical name is
    // inside: the boundary is checked on the obvious path first, the link check then refuses it.
    [Fact]
    public void KeyLexicallyOutsideTheRootIsRefused()
    {
        var key = Path.Combine(root, "elsewhere", "2026.8.18");
        Directory.CreateDirectory(Path.GetDirectoryName(key)!);

        Assert.False(VanillaCachePublish.TryPublish(Staged(), key, Cache));

        Assert.False(Directory.Exists(key));
    }

    // A link on the way is legitimate for the ROOT itself (the cache root is the caller's anchor),
    // but not for the key: the same root through a link still publishes an ordinary key.
    [Fact]
    public void PlainKeyUnderALinkedRootStillPublishes()
    {
        var real = Directory.CreateDirectory(Path.Combine(root, "real-cache")).FullName;
        var link = Path.Combine(root, "linked-cache");
        if (!TryLink(link, real)) return;

        var key = Path.Combine(link, "among-us", "steam", "2026.8.18");
        Directory.CreateDirectory(Path.GetDirectoryName(key)!);

        Assert.True(VanillaCachePublish.TryPublish(Staged(), key, link));
        Assert.Equal("fetched", File.ReadAllText(Path.Combine(real, "among-us", "steam", "2026.8.18", "Among Us.exe")));
    }

    private static bool TryLink(string link, string target)
    {
        try
        {
            Directory.CreateSymbolicLink(link, target);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or PlatformNotSupportedException)
        {
            Assert.Skip($"directory links unavailable here ({ex.GetType().Name}): {ex.Message}");
            return false;
        }
    }
}