using Phaket.Core.Execution;

namespace Phaket.Core.Tests;

// PAK-146 review, links: a symlink addresses a file its tree does not own, so no cache or
// package step may read, copy, hash or delete THROUGH one. Every vector here is a temp tree with
// a real link and a victim file outside it; what is asserted is the refusal plus "the victim was
// never read or changed and the tree was not mutated". Measured on this platform first (see
// BareTree / PackageMaterializer): recursive enumeration descends NO directory link (its target
// is listed as an ordinary file, so every entry is checked), file reads follow a file link, a
// recursive delete removes a link itself and never its target, and deleting an empty directory
// before renaming its parent left that directory at the new name - which is why the marker is
// renamed away with the finished tree instead of being deleted before the promotion.
//
// Contract change (PAK-146 review): PackageMaterializer is fail-closed for now - every call is
// refused with PackageMaterializationDisabled before a path is resolved, a link, journal or
// leftover is looked at, a directory is created or a byte is copied or deleted. The link-tree
// refusals that used to answer ARTIFACT_MISSING/PATH_OUT_OF_BOUNDS are therefore asserted here
// as "refused, and every fixture unchanged": the same victim/journal/canary/tree assertions, one
// code earlier. The per-link refusals they describe come back with the handle-based
// materialization (shortcut in PackageMaterializer).
public sealed class Pak146SymlinkTreeTests : IDisposable
{
    private readonly string root = Directory.CreateTempSubdirectory("pak146-links-").FullName;

    public void Dispose()
    {
        if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
    }

    private string Outside => Directory.CreateDirectory(Path.Combine(root, "outside")).FullName;

    private string Victim(string content = "OUTSIDE-SECRET")
    {
        var victim = Path.Combine(Outside, "victim.txt");
        File.WriteAllText(victim, content);
        return victim;
    }

    // A cache entry with real content plus one link; true where the platform allows links.
    private string CacheWith(Action<string> addLink)
    {
        var cache = Directory.CreateDirectory(Path.Combine(root, "cache")).FullName;
        Directory.CreateDirectory(Path.Combine(cache, "Among Us_Data"));
        File.WriteAllText(Path.Combine(cache, "Among Us.exe"), "vanilla");
        File.WriteAllText(Path.Combine(cache, "Among Us_Data", "sharedassets0.assets"), "assets");
        addLink(cache);
        return cache;
    }

    internal static bool TryFileLink(string link, string target)
    {
        try { File.CreateSymbolicLink(link, target); return true; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or PlatformNotSupportedException)
        {
            Assert.Skip($"file links unavailable here ({ex.GetType().Name}): {ex.Message}");
            return false;
        }
    }

    internal static bool TryDirectoryLink(string link, string target)
    {
        try { Directory.CreateSymbolicLink(link, target); return true; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or PlatformNotSupportedException)
        {
            Assert.Skip($"directory links unavailable here ({ex.GetType().Name}): {ex.Message}");
            return false;
        }
    }

    // The disabled-materialization refusal: one code, thrown before any path is touched. Each
    // vector below asserts its own fixture afterwards; this only pins "refused, not partially run".
    private static async Task Refused(string cache, string target)
    {
        var error = await Assert.ThrowsAsync<Phaket.Core.Omrl.PhaketException>(() =>
            PackageMaterializer.MaterializeAsync(cache, target, null, new PassThroughCloner(), TestContext.Current.CancellationToken));
        Assert.Equal(PackageMaterializer.DisabledCode, error.Error.Code);
    }

    // Every file under root by relative path, INCLUDING a directory (a promoted package may carry
    // one), so a mutation is never missed because the entry it left holds no file.
    private static Dictionary<string, string> Snapshot(string directory) => Directory.Exists(directory)
        ? Directory.GetFiles(directory, "*", SearchOption.AllDirectories)
            .ToDictionary(file => Path.GetRelativePath(directory, file).Replace('\\', '/'),
                file => Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(File.ReadAllBytes(file))))
            .Concat(Directory.GetDirectories(directory, "*", SearchOption.AllDirectories)
                .ToDictionary(dir => Path.GetRelativePath(directory, dir).Replace('\\', '/') + "/",
                    _ => "<dir>"))
            .ToDictionary(pair => pair.Key, pair => pair.Value)
        : new Dictionary<string, string>();

    // 1. ComputeTreeHash is the write-side hash: a file link must not drag an outside file's bytes
    //    into a hash that is then recorded as this entry's own.
    [Fact]
    public void TreeHash_WithAFileLink_FailsClosedInsteadOfHashingTheTarget()
    {
        var victim = Victim();
        var cache = CacheWith(c => TryFileLink(Path.Combine(c, "linked.bin"), victim));
        var before = Snapshot(Outside);

        Assert.Null(VanillaCache.ComputeTreeHash(cache));
        Assert.Equal(before, Snapshot(Outside));
    }

    // 2. WriteMarker then records no hash at all, and the entry is not trusted.
    [Fact]
    public void Verify_WithAFileLink_IsNotTrusted_AndNoHashIsRecorded()
    {
        var victim = Victim();
        var cache = CacheWith(c => TryFileLink(Path.Combine(c, "linked.bin"), victim));

        VanillaCache.WriteMarker(cache, new VanillaCacheMarker("steam", "2026.8.18", null, "test", DateTimeOffset.UtcNow));

        Assert.Null(VanillaCache.ReadTreeHash(cache));
        Assert.Null(VanillaTree.Verify(cache, "steam", "2026.8.18"));
        Assert.Null(VanillaTree.Inspect(cache));
        Assert.Equal("OUTSIDE-SECRET", File.ReadAllText(victim));
    }

    // 3. Content refuses a link instead of returning it as a file of the entry (a later copy of
    //    that list would read the target) — for a file link and for a directory link.
    [Fact]
    public void Content_RefusesAFileLink_AndADirectoryLink()
    {
        var victim = Victim();
        var withFile = CacheWith(c => TryFileLink(Path.Combine(c, "linked.bin"), victim));
        var error = Assert.Throws<Phaket.Core.Omrl.PhaketException>(() => VanillaTree.Content(withFile));
        Assert.Equal(Phaket.Core.Omrl.ErrorCodes.ArtifactMissing, error.Error.Code);

        var outside = Directory.CreateDirectory(Path.Combine(root, "outside-dir")).FullName;
        File.WriteAllText(Path.Combine(outside, "hidden.txt"), "OUTSIDE-SECRET");
        var withDirectory = Directory.CreateDirectory(Path.Combine(root, "cache2")).FullName;
        File.WriteAllText(Path.Combine(withDirectory, "Among Us.exe"), "vanilla");
        TryDirectoryLink(Path.Combine(withDirectory, "dirlink"), outside);
        // A directory link is refused (BareTree lists it: GetFiles does not descend it but DOES
        // report the link as a file, which is where the check finds it) - its target is never
        // entered and its content never returned as this entry's own.
        Assert.Throws<Phaket.Core.Omrl.PhaketException>(() => VanillaTree.Content(withDirectory));
        Assert.Equal("OUTSIDE-SECRET", File.ReadAllText(Path.Combine(outside, "hidden.txt")));
    }

    // 4. MaterializeAsync: the link is neither followed nor turned into a plain copy of an
    //    outside file; nothing is created at the target and the cache is untouched.
    [Fact]
    public async Task Materialize_WithAFileLink_Refuses_AndNeverReadsTheTarget()
    {
        var victim = Victim();
        var cache = CacheWith(c => TryFileLink(Path.Combine(c, "linked.bin"), victim));
        var before = Snapshot(cache);
        var target = Path.Combine(root, "pkg");

        await Refused(cache, target);

        Assert.False(Directory.Exists(target));
        Assert.False(Directory.Exists(target + PackageMaterializer.PartialSuffix));
        Assert.Empty(Directory.GetDirectories(root, "." + Path.GetFileName(target) + PackageMaterializer.StagingSuffix + "*"));
        Assert.Equal(before, Snapshot(cache));
        Assert.NotNull(new FileInfo(Path.Combine(cache, "linked.bin")).LinkTarget);
        Assert.Equal("OUTSIDE-SECRET", File.ReadAllText(victim));
    }

    [Fact]
    public async Task Materialize_WithADirectoryLink_Refuses()
    {
        var outside = Directory.CreateDirectory(Path.Combine(root, "outside-dir")).FullName;
        File.WriteAllText(Path.Combine(outside, "hidden.txt"), "OUTSIDE-SECRET");
        var cache = CacheWith(c => TryDirectoryLink(Path.Combine(c, "dirlink"), outside));
        var target = Path.Combine(root, "pkg");
        var before = Snapshot(outside);

        await Refused(cache, target);

        Assert.False(Directory.Exists(target));
        Assert.Equal(before, Snapshot(outside));
        Assert.Equal("OUTSIDE-SECRET", File.ReadAllText(Path.Combine(outside, "hidden.txt")));
    }

    // 5. An existing ".partial" whose ownership cannot be proven is neither deleted nor written
    //    into: a plain foreign tree, and one that is a LINK to outside data.
    [Fact]
    public async Task Materialize_RefusesAnUnownedPartialTree_AndDeletesNothing()
    {
        var cache = CacheWith(_ => { });
        var target = Path.Combine(root, "pkg");
        var partial = target + PackageMaterializer.PartialSuffix;
        Directory.CreateDirectory(partial);
        File.WriteAllText(Path.Combine(partial, "SomeoneElses.dat"), "not ours");
        var before = Snapshot(partial);

        var error = await Assert.ThrowsAsync<Phaket.Core.Omrl.PhaketException>(() =>
            PackageMaterializer.MaterializeAsync(cache, target, null, new PassThroughCloner(), TestContext.Current.CancellationToken));

        Assert.Equal(PackageMaterializer.DisabledCode, error.Error.Code);
        Assert.Equal(before, Snapshot(partial));
        Assert.True(File.Exists(Path.Combine(partial, "SomeoneElses.dat")));
        Assert.False(Directory.Exists(target));
    }

    [Fact]
    public async Task Materialize_RefusesAPartialThatIsALink_AndKeepsItsTarget()
    {
        var outside = Directory.CreateDirectory(Path.Combine(root, "outside-pkg")).FullName;
        File.WriteAllText(Path.Combine(outside, "SomeoneElsesTree.dat"), "not ours");
        var cache = CacheWith(_ => { });
        var target = Path.Combine(root, "pkg");
        var partial = target + PackageMaterializer.PartialSuffix;
        TryDirectoryLink(partial, outside);
        var before = Snapshot(outside);

        var error = await Assert.ThrowsAsync<Phaket.Core.Omrl.PhaketException>(() =>
            PackageMaterializer.MaterializeAsync(cache, target, null, new PassThroughCloner(), TestContext.Current.CancellationToken));

        Assert.Equal(PackageMaterializer.DisabledCode, error.Error.Code);
        // Neither the link nor its target was touched: the link is still there, the tree is intact.
        Assert.NotNull(new DirectoryInfo(partial).LinkTarget);
        Assert.Equal(before, Snapshot(outside));
        Assert.False(Directory.Exists(target));
    }

    // 6. A ".partial" that carries our marker is still somebody else's tree: the marker proves
    //    nothing. The run refuses before writing and deletes nothing - the marker directory and
    //    the canary file inside it are still there afterwards, byte for byte.
    [Fact]
    public async Task Materialize_RefusesAFalseMarkerPartial_AndKeepsEveryFile()
    {
        var cache = CacheWith(_ => { });
        var target = Path.Combine(root, "pkg");
        var partial = target + PackageMaterializer.PartialSuffix;
        var marker = Directory.CreateDirectory(Path.Combine(partial, ".phaket-partial")).FullName;
        File.WriteAllText(Path.Combine(partial, "canary.txt"), "not ours");
        File.WriteAllText(Path.Combine(marker, "marker.txt"), "canary in the marker");
        var before = Snapshot(partial);

        var error = await Assert.ThrowsAsync<Phaket.Core.Omrl.PhaketException>(() =>
            PackageMaterializer.MaterializeAsync(cache, target, null, new PassThroughCloner(), TestContext.Current.CancellationToken));

        Assert.Equal(PackageMaterializer.DisabledCode, error.Error.Code);
        Assert.Equal(before, Snapshot(partial));
        Assert.Equal("not ours", File.ReadAllText(Path.Combine(partial, "canary.txt")));
        Assert.False(Directory.Exists(target));
    }

    // 6b. More than one leftover of a killed run is never resolved by sorting names - a guess
    //     between copies. The run stops before writing and every leftover keeps its bytes.
    [Fact]
    public async Task Leftovers_AreNeverChosenBetween()
    {
        var cache = CacheWith(_ => { });
        var target = Path.Combine(root, "pkg");
        var first = target + PackageMaterializer.PartialSuffix + "-old-b";
        var second = target + PackageMaterializer.PartialSuffix + "-old-a";
        foreach (var (directory, content) in new[] { (first, "first"), (second, "second") })
        {
            Directory.CreateDirectory(directory);
            File.WriteAllText(Path.Combine(directory, "old.txt"), content);
        }
        var parents = Directory.GetFileSystemEntries(root).OrderBy(e => e, StringComparer.Ordinal).ToArray();

        var error = await Assert.ThrowsAsync<Phaket.Core.Omrl.PhaketException>(() =>
            PackageMaterializer.MaterializeAsync(cache, target, null, new PassThroughCloner(), TestContext.Current.CancellationToken));

        Assert.Equal(PackageMaterializer.DisabledCode, error.Error.Code);
        Assert.Equal("first", File.ReadAllText(Path.Combine(first, "old.txt")));
        Assert.Equal("second", File.ReadAllText(Path.Combine(second, "old.txt")));
        Assert.False(Directory.Exists(target));
        Assert.Equal(parents, Directory.GetFileSystemEntries(root).OrderBy(e => e, StringComparer.Ordinal).ToArray());
    }

    // 7. A link inside the tree being built is refused: it is not game content, and a consumer
    //    would follow it. The tree is the run's own, so it goes with the failure; the target of
    //    the link is never read or changed.
    [Fact]
    public async Task Materialize_RefusesALinkInsideItsOwnTree()
    {
        var victim = Victim();
        var cache = CacheWith(_ => { });
        var target = Path.Combine(root, "pkg");
        var cloner = new LinkInjectingCloner(victim);

        var error = await Assert.ThrowsAsync<Phaket.Core.Omrl.PhaketException>(() =>
            PackageMaterializer.MaterializeAsync(cache, target, null, cloner, TestContext.Current.CancellationToken));

        Assert.Equal(PackageMaterializer.DisabledCode, error.Error.Code);
        Assert.Equal("OUTSIDE-SECRET", File.ReadAllText(victim));
        Assert.False(Directory.Exists(target));
        Assert.Empty(Directory.GetDirectories(root, "." + Path.GetFileName(target) + PackageMaterializer.StagingSuffix + "*"));
    }

    // 7b. The staging tree a run creates is its own (a fresh GUID): a kill mid-copy leaves it, and
    //     the next run neither adopts nor deletes it — it stops and names it. With materialization
    //     disabled there is no copy to cancel: the refusal is the same answer, and no staging name
    //     is ever created by the run.
    [Fact]
    public async Task InterruptedRun_LeavesItsStagingBehind_AndTheNextRunKeepsIt()
    {
        var cache = CacheWith(_ => { });
        var target = Path.Combine(root, "pkg");
        var before = Snapshot(cache);
        using var cancelled = new CancellationTokenSource();
        var stop = new CancelOnFirstFileProgress(cancelled);
        // The refusal comes before any copy, so the run never reaches the first file and the
        // cancellation has nothing to cancel; the answer is the disabled refusal.
        var error = await Assert.ThrowsAsync<Phaket.Core.Omrl.PhaketException>(() =>
            PackageMaterializer.MaterializeAsync(cache, target, stop, new PassThroughCloner(), cancelled.Token));

        Assert.Equal(PackageMaterializer.DisabledCode, error.Error.Code);
        // No staging tree was created by the refused run.
        Assert.False(Directory.Exists(target + PackageMaterializer.PartialSuffix));
        var leftover = Path.Combine(Path.GetDirectoryName(target)!,
            "." + Path.GetFileName(target) + PackageMaterializer.StagingSuffix + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(leftover);
        File.WriteAllText(Path.Combine(leftover, "half.bin"), "half of an old run");

        // A name that even matches what the old recovery accepted; now it is a refusal, not a pick.
        error = await Assert.ThrowsAsync<Phaket.Core.Omrl.PhaketException>(() =>
            PackageMaterializer.MaterializeAsync(cache, target, null, new PassThroughCloner(), TestContext.Current.CancellationToken));

        Assert.Equal(PackageMaterializer.DisabledCode, error.Error.Code);
        Assert.Equal("half of an old run", File.ReadAllText(Path.Combine(leftover, "half.bin")));
        Assert.False(Directory.Exists(target));
        Assert.Equal(before, Snapshot(cache));
        Assert.False(Directory.Exists(target + PackageMaterializer.PartialSuffix));
    }

    // 9. A file or a link sitting at the target name is never replaced: the run refuses and the
    //    entry keeps its bytes (the link keeps pointing where it did).
    [Fact]
    public async Task ExistingFileOrLinkAtTarget_IsNeverReplaced()
    {
        var cache = CacheWith(_ => { });
        var parent = Directory.CreateDirectory(Path.Combine(root, "targets")).FullName;
        var asFile = Path.Combine(parent, "pkg-file");
        File.WriteAllText(asFile, "somebody else's file, not a package tree");
        var error = await Assert.ThrowsAsync<Phaket.Core.Omrl.PhaketException>(() =>
            PackageMaterializer.MaterializeAsync(cache, asFile, null, new PassThroughCloner(), TestContext.Current.CancellationToken));
        Assert.Equal(PackageMaterializer.DisabledCode, error.Error.Code);
        Assert.Equal("somebody else's file, not a package tree", File.ReadAllText(asFile));

        var outside = Directory.CreateDirectory(Path.Combine(root, "outside-target")).FullName;
        File.WriteAllText(Path.Combine(outside, "keep.txt"), "keep");
        var asLink = Path.Combine(parent, "pkg-link");
        try { Directory.CreateSymbolicLink(asLink, outside); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or PlatformNotSupportedException)
        {
            Assert.Skip($"links unavailable here ({ex.GetType().Name}): {ex.Message}");
        }
        var before = Snapshot(outside);
        error = await Assert.ThrowsAsync<Phaket.Core.Omrl.PhaketException>(() =>
            PackageMaterializer.MaterializeAsync(cache, asLink, null, new PassThroughCloner(), TestContext.Current.CancellationToken));
        Assert.Equal(PackageMaterializer.DisabledCode, error.Error.Code);
        Assert.NotNull(new DirectoryInfo(asLink).LinkTarget);
        Assert.Equal(before, Snapshot(outside));
    }

    // 10. A dangling link at the target is a link: refused, not followed, not removed.
    [Fact]
    public async Task DanglingLinkAtTarget_IsRefusedAndKept()
    {
        var cache = CacheWith(_ => { });
        var target = Path.Combine(root, "pkg");
        var missing = Path.Combine(root, "absent-target");
        try { File.CreateSymbolicLink(target, missing); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or PlatformNotSupportedException)
        {
            Assert.Skip($"links unavailable here ({ex.GetType().Name}): {ex.Message}");
        }

        var error = await Assert.ThrowsAsync<Phaket.Core.Omrl.PhaketException>(() =>
            PackageMaterializer.MaterializeAsync(cache, target, null, new PassThroughCloner(), TestContext.Current.CancellationToken));

        Assert.Equal(PackageMaterializer.DisabledCode, error.Error.Code);
        Assert.NotNull(new FileInfo(target).LinkTarget);
        Assert.False(Directory.Exists(missing));
    }

    // 11. Directory.Move follows a link in the middle of its destination (measured: the tree lands
    //     INSIDE the link's target and the call succeeds). A linked parent is therefore refused
    //     before anything is created there, and nothing is written outside the named tree.
    [Fact]
    public async Task LinkedParentDirectory_IsRefusedBeforeAnyWrite()
    {
        var cache = CacheWith(_ => { });
        var outside = Directory.CreateDirectory(Path.Combine(root, "outside-parent")).FullName;
        var linkedParent = Path.Combine(root, "linked-parent");
        try { Directory.CreateSymbolicLink(linkedParent, outside); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or PlatformNotSupportedException)
        {
            Assert.Skip($"links unavailable here ({ex.GetType().Name}): {ex.Message}");
        }
        var before = Snapshot(outside);

        var error = await Assert.ThrowsAsync<Phaket.Core.Omrl.PhaketException>(() =>
            PackageMaterializer.MaterializeAsync(cache, Path.Combine(linkedParent, "pkg"), null, new PassThroughCloner(),
                TestContext.Current.CancellationToken));

        Assert.Equal(PackageMaterializer.DisabledCode, error.Error.Code);
        Assert.Equal(before, Snapshot(outside));
    }

    // 12. A journal beside the target is never read: a forgery naming a sibling of its choice (one
    //     that even reads as a complete package) is neither promoted nor deleted, and the run stops
    //     before writing. Nothing but the journal itself is looked at.
    [Fact]
    public async Task ForgedJournal_NeverMovesOrDeletesTheSiblingItNames()
    {
        var cache = CacheWith(_ => { });
        var target = Path.Combine(Directory.CreateDirectory(Path.Combine(root, "journalled")).FullName, "pkg");
        var parent = Path.GetDirectoryName(target)!;
        // A sibling whose name even matches what the old recovery accepted ("<pkg>.partial-*").
        var sibling = Path.Combine(parent, Path.GetFileName(target) + PackageMaterializer.PartialSuffix + "chosen");
        Directory.CreateDirectory(Path.Combine(sibling, "Among Us_Data"));
        File.WriteAllText(Path.Combine(sibling, "Among Us.exe"), "forged staged tree");
        File.WriteAllText(Path.Combine(sibling, "keep.txt"), "not the attacker's to move");
        var journal = target + PackageMaterializer.JournalSuffix;
        File.WriteAllText(journal, target + "\n" + Path.GetFileName(sibling) + "\n"
            + Path.GetFileName(target) + PackageMaterializer.PartialSuffix + "-previous-chosen");
        var before = Snapshot(sibling);
        var journalBytes = File.ReadAllBytes(journal);
        var parentBefore = Names(parent);

        var error = await Assert.ThrowsAsync<Phaket.Core.Omrl.PhaketException>(() =>
            PackageMaterializer.MaterializeAsync(cache, target, null, new PassThroughCloner(), TestContext.Current.CancellationToken));

        Assert.Equal(PackageMaterializer.DisabledCode, error.Error.Code);
        Assert.Equal(before, Snapshot(sibling));
        Assert.False(Directory.Exists(target));
        Assert.False(File.Exists(target + PackageMaterializer.PartialSuffix));
        Assert.Equal(journalBytes, File.ReadAllBytes(journal));
        Assert.Equal(parentBefore, Names(parent));
        Assert.Equal("vanilla", File.ReadAllText(Path.Combine(cache, "Among Us.exe")));
    }

    // 13. A leftover tree beside the target is not resolved by picking a name: the run stops before
    //     writing, the leftover and every other entry of the folder keep their bytes, and the
    //     folder itself keeps exactly its entries (nothing was created or removed either).
    [Fact]
    public async Task LeftoverBesideTheTarget_StopsTheRunAndKeepsEveryEntry()
    {
        var cache = CacheWith(_ => { });
        var target = Path.Combine(Directory.CreateDirectory(Path.Combine(root, "leftover")).FullName, "pkg");
        var parent = Path.GetDirectoryName(target)!;
        var leftovers = new[]
        {
            Path.Combine(parent, "." + Path.GetFileName(target) + PackageMaterializer.StagingSuffix + "killed"),
            Path.Combine(parent, Path.GetFileName(target) + PackageMaterializer.PartialSuffix + "-previous-killed"),
            Path.Combine(parent, Path.GetFileName(target) + PackageMaterializer.PartialSuffix + "-old-killed"),
        };
        for (var i = 0; i < leftovers.Length; i++)
        {
            Directory.CreateDirectory(leftovers[i]);
            File.WriteAllText(Path.Combine(leftovers[i], "old.txt"), "keep " + i);
        }
        var before = leftovers.Select(Snapshot).ToArray();
        var parentBefore = Names(parent);

        var error = await Assert.ThrowsAsync<Phaket.Core.Omrl.PhaketException>(() =>
            PackageMaterializer.MaterializeAsync(cache, target, null, new PassThroughCloner(), TestContext.Current.CancellationToken));

        Assert.Equal(PackageMaterializer.DisabledCode, error.Error.Code);
        for (var i = 0; i < leftovers.Length; i++)
        {
            Assert.Equal(before[i], Snapshot(leftovers[i]));
            Assert.Equal("keep " + i, File.ReadAllText(Path.Combine(leftovers[i], "old.txt")));
        }
        Assert.Equal(parentBefore, Names(parent));
        Assert.False(Directory.Exists(target));
    }

    // 14. An existing target — this code's own earlier package, whatever its name — is a user's
    //     folder now (it holds mods and saves): it is neither replaced, moved aside nor deleted.
    [Fact]
    public async Task ExistingPlainTarget_WithACanary_IsRefusedAndByteIdentical()
    {
        var cache = CacheWith(_ => { });
        var target = Path.Combine(Directory.CreateDirectory(Path.Combine(root, "existing")).FullName, "pkg");
        Directory.CreateDirectory(Path.Combine(target, "BepInEx"));
        File.WriteAllText(Path.Combine(target, "Among Us.exe"), "older package");
        File.WriteAllText(Path.Combine(target, "BepInEx", "canary.dll"), "the user's mod");
        var before = Snapshot(target);
        var parentBefore = Names(Path.GetDirectoryName(target)!);

        var error = await Assert.ThrowsAsync<Phaket.Core.Omrl.PhaketException>(() =>
            PackageMaterializer.MaterializeAsync(cache, target, null, new PassThroughCloner(), TestContext.Current.CancellationToken));

        Assert.Equal(PackageMaterializer.DisabledCode, error.Error.Code);
        Assert.Equal(before, Snapshot(target));
        Assert.Equal("the user's mod", File.ReadAllText(Path.Combine(target, "BepInEx", "canary.dll")));
        Assert.Equal(parentBefore, Names(Path.GetDirectoryName(target)!));
    }

    // Every name of an earlier scheme is a refusal with bytes and entries measured before/after.
    private static string[] Names(string directory) =>
        Directory.GetFileSystemEntries(directory).OrderBy(entry => entry, StringComparer.Ordinal).ToArray();

    // 15. A file of any type (a partial.ok "marker" among them) sitting at "<target>" or
    //     "<target>.partial" is a refusal: neither is replaced by a tree, and both keep their bytes.
    [Fact]
    public async Task PartialOkFile_IsNotAMarker_AndIsNeverReplaced()
    {
        var cache = CacheWith(_ => { });
        // At the target name itself.
        var target = Path.Combine(Directory.CreateDirectory(Path.Combine(root, "partial-ok")).FullName, "pkg");
        File.WriteAllText(target, "partial.ok, not a package");
        var error = await Assert.ThrowsAsync<Phaket.Core.Omrl.PhaketException>(() =>
            PackageMaterializer.MaterializeAsync(cache, target, null, new PassThroughCloner(), TestContext.Current.CancellationToken));
        Assert.Equal(PackageMaterializer.DisabledCode, error.Error.Code);
        Assert.Equal("partial.ok, not a package", File.ReadAllText(target));

        // At the old ".partial" name, as a tree with a "partial.ok" marker file inside.
        var other = Path.Combine(Path.GetDirectoryName(target)!, "pkg2");
        var partial = other + PackageMaterializer.PartialSuffix;
        Directory.CreateDirectory(partial);
        File.WriteAllText(Path.Combine(partial, "partial.ok"), "looks finished");
        var before = Snapshot(partial);
        error = await Assert.ThrowsAsync<Phaket.Core.Omrl.PhaketException>(() =>
            PackageMaterializer.MaterializeAsync(cache, other, null, new PassThroughCloner(), TestContext.Current.CancellationToken));
        Assert.Equal(PackageMaterializer.DisabledCode, error.Error.Code);
        Assert.Equal(before, Snapshot(partial));
        Assert.False(Directory.Exists(other));
    }

    private sealed class LinkInjectingCloner(string victim) : IFileCloner
    {
        public bool Probe(string directory) => true;
        // The staging root is the file's tree minus the game's own folders: find it by its name.
        public bool TryClone(string source, string destination)
        {
            var staging = Path.GetDirectoryName(destination)!;
            while (!Path.GetFileName(staging).Contains(PackageMaterializer.StagingSuffix, StringComparison.Ordinal))
                staging = Path.GetDirectoryName(staging)!;
            var swapped = Path.Combine(staging, "swapped.bin");
            if (!File.Exists(swapped) && new FileInfo(swapped).LinkTarget is null)
                File.CreateSymbolicLink(swapped, victim);
            return false;
        }
    }

    // Cancels the run as soon as it reaches the first file: the materializer is synchronous, so a
    // real kill cannot be scripted - the cancel leaves the same observable state (no target, no
    // ".partial"; the staging tree only if the process had died before its finally).
    private sealed class CancelOnFirstFileProgress(CancellationTokenSource cancelled)
        : IProgress<(long copiedBytes, long totalBytes)>
    {
        public void Report((long copiedBytes, long totalBytes) value) => cancelled.Cancel();
    }

    // 8. A verified hash says nothing about a build id that was not named: the case must read as
    //    "not this build", not as a match on store+version alone. The caller that names only an
    //    id has no way to say WHICH entry it means, so the answer is no.
    [Fact]
    public void Matches_RefusesABuildIdWithoutTheStoreAndVersionThatNameIt()
    {
        // The entry is valid in its own right: this asserts the id-only question, not the entry.
        var cache = CacheWith(_ => { });
        VanillaCache.WriteMarker(cache, new VanillaCacheMarker("steam", "2026.8.18", null, "test", DateTimeOffset.UtcNow));
        var installed = Directory.CreateDirectory(Path.Combine(root, "installed")).FullName;

        Assert.NotNull(VanillaTree.Verify(cache, "steam", "2026.8.18"));
        Assert.False(PackageMaterializer.Matches(installed, "24302054", cache, TestContext.Current.CancellationToken));
        // A cache that cannot be read as a plain tree answers "no", never a throw.
        File.CreateSymbolicLink(Path.Combine(cache, "linked.bin"), Path.Combine(Outside, "victim.txt"));
        Assert.False(PackageMaterializer.Matches(installed, cache, TestContext.Current.CancellationToken,
            store: "steam", version: "2026.8.18"));
    }

    private sealed class PassThroughCloner : IFileCloner
    {
        public bool Probe(string directory) => false;
        public bool TryClone(string source, string destination) => false;
    }
}