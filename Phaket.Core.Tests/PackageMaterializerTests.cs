using System.Security.Cryptography;
using Phaket.Core.Execution;
using Phaket.Core.Omrl;

namespace Phaket.Core.Tests;

// PAK-146, re-enabled in 0.1: a package tree is built beside its target and promoted with a
// no-replace rename. The review's safety properties are the contract: an existing target and every
// sibling (old staging names, journals, partials) are never adopted, replaced or deleted; cleanup
// removes only the staging tree the run itself created; a name taken during the copy is refused.
public sealed class PackageMaterializerTests : IDisposable
{
    private readonly string root = Path.Combine(Path.GetTempPath(), "phaket-pak146-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
    }

    private sealed class FakeCloner(bool probe, Func<string, string, bool>? clone = null) : IFileCloner
    {
        public int Probes, Clones;
        public bool Probe(string directory) { Probes++; return probe; }
        public bool TryClone(string source, string destination)
        {
            Clones++;
            return clone?.Invoke(source, destination) ?? false;
        }
    }

    // Non-trivial fixture: nested directories, random binaries, an empty file, Polish names.
    private string CreateCache(bool withManifest = true)
    {
        var cache = Path.Combine(root, "cache");
        Directory.CreateDirectory(Path.Combine(cache, "Among Us_Data", "StreamingAssets", "Polski katalog"));
        File.WriteAllBytes(Path.Combine(cache, "Among Us.exe"), RandomNumberGenerator.GetBytes(4096));
        File.WriteAllBytes(Path.Combine(cache, "Among Us_Data", "sharedassets0.assets"), RandomNumberGenerator.GetBytes(70000));
        File.WriteAllText(Path.Combine(cache, "Among Us_Data", "StreamingAssets", "Polski katalog", "Zażółć gęślą jaźń.txt"), "ogonki");
        File.WriteAllBytes(Path.Combine(cache, "empty.bin"), []);
        if (withManifest)
        {
            VanillaCache.WriteMarker(cache, new VanillaCacheMarker("steam", "2026.8.18", "123", "host-runner", DateTimeOffset.UtcNow));
            Assert.NotNull(VanillaCache.ReadTreeHash(cache));
        }
        return cache;
    }

    private static CancellationToken CT => TestContext.Current.CancellationToken;

    private static string Text(string directory) => string.Join("\n",
        Directory.GetFiles(directory, "*", SearchOption.AllDirectories)
            .OrderBy(path => path, StringComparer.Ordinal)
            .Select(path => Path.GetRelativePath(directory, path) + "=" + File.ReadAllText(path)));

    // The source is only ever read here to compare it before and after: nothing is written into it.
    private static string TreeBytes(string directory) => string.Join("\n",
        Directory.GetFiles(directory, "*", SearchOption.AllDirectories)
            .OrderBy(path => path, StringComparer.Ordinal)
            .Select(path => Path.GetRelativePath(directory, path) + "=" + Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(path)))));

    private static string StagingPattern(string target) => "." + Path.GetFileName(target) + PackageMaterializer.StagingSuffix + "*";

    private static string[] Siblings(string parent) =>
        Directory.GetFileSystemEntries(parent).Select(Path.GetFileName).Order(StringComparer.Ordinal).ToArray()!;

    [Fact]
    public async Task RoundTrip_BuildsTheCacheContentWithoutMetadataAndLeavesNoStaging()
    {
        var cache = CreateCache();
        var before = TreeBytes(cache);
        var target = Path.Combine(root, "packages", "pkg");
        var reported = new List<(long, long)>();

        var created = await PackageMaterializer.MaterializeAsync(cache, target, new SyncProgress(reported.Add), new FakeCloner(probe: false), CT);

        Assert.Equal(before, TreeBytes(cache)); // the cache is only read
        Assert.False(File.Exists(Path.Combine(target, VanillaCache.MarkerFileName)));
        Assert.False(File.Exists(Path.Combine(target, PackageMaterializer.OwnerFileName)));
        Assert.Equal(File.ReadAllBytes(Path.Combine(cache, "Among Us.exe")), File.ReadAllBytes(Path.Combine(target, "Among Us.exe")));
        Assert.Equal("ogonki", File.ReadAllText(Path.Combine(target, "Among Us_Data", "StreamingAssets", "Polski katalog", "Zażółć gęślą jaźń.txt")));
        Assert.Equal(4, created.Count);
        Assert.All(created, path => Assert.True(File.Exists(path)));
        Assert.Equal(["pkg"], Siblings(Path.GetDirectoryName(target)!));
        Assert.Equal(reported[^1].Item2, reported[^1].Item1);
    }

    [Fact]
    public async Task ClonePath_IsUsedWhenItSucceeds()
    {
        var cache = CreateCache();
        var cloner = new FakeCloner(probe: true, clone: (s, d) => { File.Copy(s, d); return true; });
        await PackageMaterializer.MaterializeAsync(cache, Path.Combine(root, "pkg"), null, cloner, CT);
        Assert.Equal(1, cloner.Probes);
        Assert.Equal(4, cloner.Clones);
    }

    // A tree already at the target (someone else's, with a canary) is refused, never replaced,
    // adopted or deleted, and no staging sibling appears beside it.
    [Fact]
    public async Task ExistingTargetWithCanary_IsRefusedAndNeverTouched()
    {
        var cache = CreateCache();
        var target = Path.Combine(root, "pkg");
        Directory.CreateDirectory(target);
        var canary = Path.Combine(target, "previous.txt");
        File.WriteAllText(canary, "old");
        var cloner = new FakeCloner(probe: true);

        var error = await Assert.ThrowsAsync<PhaketException>(() => PackageMaterializer.MaterializeAsync(cache, target, null, cloner, CT));

        Assert.Equal(ErrorCodes.ArtifactMissing, error.Error.Code);
        Assert.Equal("old", File.ReadAllText(canary));
        Assert.Equal(["previous.txt"], Directory.GetFiles(target).Select(Path.GetFileName));
        Assert.Empty(Directory.GetDirectories(root, StagingPattern(target)));
        Assert.Equal(0, cloner.Probes);
    }

    // Leftovers beside the target (an old staging name, a journal, a "<target>.partial") are
    // neither read, restored, completed nor removed, and no tree is built beside them.
    [Fact]
    public async Task LeftoversAndJournals_BesideTheTarget_StopTheRunAndAreKept()
    {
        var cache = CreateCache();
        var target = Path.Combine(root, "pkg");
        foreach (var leftover in new[]
        {
            target + PackageMaterializer.PartialSuffix,
            target + PackageMaterializer.JournalSuffix,
            Path.Combine(root, "." + Path.GetFileName(target) + PackageMaterializer.StagingSuffix + "old"),
        })
        {
            Directory.CreateDirectory(leftover);
            File.WriteAllText(Path.Combine(leftover, "keep.txt"), "someone else's folder");
            var before = Text(leftover);
            var cloner = new FakeCloner(probe: true);

            var error = await Assert.ThrowsAsync<PhaketException>(() => PackageMaterializer.MaterializeAsync(cache, target, null, cloner, CT));

            Assert.Equal(ErrorCodes.ArtifactMissing, error.Error.Code);
            Assert.Equal(before, Text(leftover));
            Assert.Equal(0, cloner.Probes);
            Assert.False(Directory.Exists(target));
            Directory.Delete(leftover, recursive: true);
        }
    }

    // A failed copy removes only its own staging tree and leaves the target absent.
    [Fact]
    public async Task FailedCopy_RemovesItsOwnStagingAndKeepsTargetAbsent()
    {
        var cache = CreateCache();
        var target = Path.Combine(root, "pkg");
        int calls = 0;
        var cloner = new FakeCloner(probe: true, clone: (s, d) => { if (++calls == 3) throw new IOException("disk gone"); File.Copy(s, d); return true; });

        await Assert.ThrowsAsync<IOException>(() => PackageMaterializer.MaterializeAsync(cache, target, null, cloner, CT));

        Assert.False(Directory.Exists(target));
        Assert.Empty(Directory.GetDirectories(root, StagingPattern(target)));
    }

    // A tree swapped in at the staging name while the copy runs is not ours: the cleanup of the
    // failed run never deletes it (it lacks this run's token).
    [Fact]
    public async Task SwappedStaging_IsNotDeletedByTheCleanup()
    {
        var cache = CreateCache();
        var target = Path.Combine(root, "pkg");
        var elsewhere = Path.Combine(root, "moved-away");
        string? swapped = null;
        var cloner = new FakeCloner(probe: true, clone: (_, d) =>
        {
            var staging = Directory.GetDirectories(root, StagingPattern(target)).Single();
            Directory.Move(staging, elsewhere);
            Directory.CreateDirectory(Path.Combine(staging, "nested"));
            File.WriteAllText(Path.Combine(staging, "nested", "keep.txt"), "not ours");
            swapped = staging;
            throw new IOException("swapped");
        });

        await Assert.ThrowsAsync<IOException>(() => PackageMaterializer.MaterializeAsync(cache, target, null, cloner, CT));

        Assert.Equal("not ours", File.ReadAllText(Path.Combine(swapped!, "nested", "keep.txt")));
        Assert.False(Directory.Exists(target));
    }

    // The no-replace promotion: a name that appears during the copy is refused by the rename and
    // keeps its content; the run's staging tree is removed.
    [Fact]
    public async Task TargetAppearingDuringTheCopy_IsRefusedAndKeepsItsContent()
    {
        var cache = CreateCache();
        var target = Path.Combine(root, "pkg");
        var cloner = new FakeCloner(probe: true, clone: (s, d) =>
        {
            if (!Directory.Exists(target)) { Directory.CreateDirectory(target); File.WriteAllText(Path.Combine(target, "theirs.txt"), "x"); }
            File.Copy(s, d);
            return true;
        });

        var error = await Assert.ThrowsAsync<PhaketException>(() => PackageMaterializer.MaterializeAsync(cache, target, null, cloner, CT));

        Assert.Equal(ErrorCodes.ArtifactMissing, error.Error.Code);
        Assert.Equal(["theirs.txt"], Directory.GetFiles(target).Select(Path.GetFileName));
        Assert.Empty(Directory.GetDirectories(root, StagingPattern(target)));
    }

    [Fact]
    public async Task CancelledRequest_LeavesNothing()
    {
        var cache = CreateCache();
        var target = Path.Combine(root, "pkg");
        using var cancel = new CancellationTokenSource();
        var cloner = new FakeCloner(probe: true, clone: (s, d) => { File.Copy(s, d); cancel.Cancel(); return true; });

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => PackageMaterializer.MaterializeAsync(cache, target, null, cloner, cancel.Token));

        Assert.False(Directory.Exists(target));
        Assert.Empty(Directory.GetDirectories(root, StagingPattern(target)));
    }

    [Fact]
    public async Task InsufficientSpace_IsRefusedBeforeAnythingIsCreated()
    {
        var cache = CreateCache();
        var target = Path.Combine(root, "packages", "pkg");
        var cloner = new FakeCloner(probe: true);

        var error = await Assert.ThrowsAsync<PhaketException>(() => PackageMaterializer.MaterializeAsync(cache, target, null, cloner, CT, _ => 0));

        Assert.Equal(ErrorCodes.DiskFull, error.Error.Code);
        Assert.Equal(0, cloner.Probes);
        Assert.False(Directory.Exists(Path.Combine(root, "packages")));
    }

    // The cache is never written: a target that is an alias of the source, or one inside it, is refused.
    [Fact]
    public async Task SourceAndTargetAliases_AreRefused()
    {
        var cache = CreateCache();
        var alias = Path.Combine(root, "alias-of-cache");
        Pak146SymlinkTreeTests.TryDirectoryLink(alias, cache);
        var before = TreeBytes(cache);

        await Assert.ThrowsAsync<PhaketException>(() => PackageMaterializer.MaterializeAsync(cache, Path.Combine(alias, "pkg"), null, new FakeCloner(probe: true), CT));
        await Assert.ThrowsAsync<PhaketException>(() => PackageMaterializer.MaterializeAsync(alias, Path.Combine(root, "pkg"), null, new FakeCloner(probe: true), CT));
        await Assert.ThrowsAsync<PhaketException>(() => PackageMaterializer.MaterializeAsync(cache, Path.Combine(cache, "nested"), null, new FakeCloner(probe: true), CT));

        Assert.Equal(before, TreeBytes(cache));
        Assert.False(Directory.Exists(Path.Combine(cache, "nested")));
    }

    [Fact]
    public async Task CacheHashMismatch_IsDetectedAndNothingIsPromoted()
    {
        var cache = CreateCache();
        File.WriteAllText(Path.Combine(cache, "empty.bin"), "tampered after the marker");
        var target = Path.Combine(root, "pkg");

        var error = await Assert.ThrowsAsync<PhaketException>(() => PackageMaterializer.MaterializeAsync(cache, target, null, new FakeCloner(probe: false), CT));

        Assert.Equal(ErrorCodes.ArtifactHashMismatch, error.Error.Code);
        Assert.False(Directory.Exists(target));
    }

    // The single-file entry the executor goes through (BareTree.CopyFile -> here) copies into a
    // plain tree and refuses a destination that is a link.
    [Fact]
    public void CopyOne_CopiesIntoAPlainTreeAndRefusesALinkDestination()
    {
        var cache = CreateCache();
        var source = Path.Combine(cache, "Among Us.exe");
        var destination = Path.Combine(root, "tree", "dir", "copy.bin");

        PackageMaterializer.CopyOne(source, destination);
        Assert.Equal(File.ReadAllBytes(source), File.ReadAllBytes(destination));

        var outside = Path.Combine(root, "outside.bin");
        File.WriteAllText(outside, "keep");
        var link = Path.Combine(root, "tree", "link.bin");
        Pak146SymlinkTreeTests.TryFileLink(link, outside);
        Assert.Throws<PhaketException>(() => PackageMaterializer.CopyOne(source, link));
        Assert.Equal("keep", File.ReadAllText(outside));
    }

    private sealed class SyncProgress(Action<(long, long)> report) : IProgress<(long, long)>
    {
        public void Report((long, long) value) => report(value);
    }

    // The name decisions the closed half kept for its re-enable are still the ones tested here:
    // a staging name is a hidden sibling of the target that nothing holds, and a refusal of it
    // carries a path. (Internal: this assembly, the way PlanExecutor reaches them.)
    [Fact]
    public void KeptStagingName_IsAHiddenFreeSiblingOfTheTarget()
    {
        var parent = Directory.CreateDirectory(Path.Combine(root, "packages")).FullName;
        var first = PackageMaterializer.NewStaging(parent, "pkg");
        var second = PackageMaterializer.NewStaging(parent, "pkg");
        Directory.CreateDirectory(first); // the run that owns the name creates it

        Assert.Equal(parent, Path.GetDirectoryName(first));
        Assert.StartsWith(".pkg" + PackageMaterializer.StagingSuffix, Path.GetFileName(first), StringComparison.Ordinal);
        Assert.NotEqual(first, second);
        Assert.False(Path.Exists(second));
        var refusal = PackageMaterializer.Unresolved("reason", first);
        Assert.Equal(ErrorCodes.ArtifactMissing, refusal.Error.Code);
        Assert.Equal(first, refusal.Error.Parameters["path"]);
        Assert.Equal("reason", refusal.Error.Parameters["reason"]);
    }

    [Fact]
    public void Probe_ReportsTheTemporaryVolume()
    {
        var directory = Path.Combine(root, "probe");
        var support = PackageMaterializer.TryDetectCloneSupport(directory);
        Assert.Contains(support, new[] { CloneSupport.None, CloneSupport.BtrfsOrXfs, CloneSupport.ReFS, CloneSupport.Unknown });
        // Scratch files never survive the probe.
        Assert.Empty(Directory.GetFiles(directory));
    }

    // Gates on the real filesystem: a reflink clone plus a write to the copy must leave the
    // source unchanged (copy-on-write). Runs where the volume answers (btrfs/XFS homedir,
    // ReFS on Windows); /tmp on tmpfs and NTFS cannot, so the test returns early.
    [Fact]
    public async Task Reflink_IsCopyOnWrite_AndLeavesSourceUnchanged()
    {
        foreach (var candidate in CloneCandidates())
        {
            // An answered "no" on this volume: probe for a clone-capable one next.
            var support = PackageMaterializer.TryDetectCloneSupport(candidate);
            if (support is not (CloneSupport.BtrfsOrXfs or CloneSupport.ReFS)) continue;
            var work = Path.Combine(candidate, "phaket-pak146-cow-" + Guid.NewGuid().ToString("N"));
            try
            {
                var cache = Path.Combine(work, "cache");
                Directory.CreateDirectory(cache);
                var bytes = RandomNumberGenerator.GetBytes(200_000);
                var source = Path.Combine(cache, "asset.bin");
                File.WriteAllBytes(source, bytes);

                var copy = Path.Combine(work, "pkg", "asset.bin");
                Directory.CreateDirectory(Path.GetDirectoryName(copy)!);
                Assert.Equal(PackageMaterializer.CloneResult.Success, PackageMaterializer.TryCloneFile(source, copy));
                await using (var stream = new FileStream(copy, FileMode.Open, FileAccess.Write))
                {
                    stream.WriteByte(0xFF);
                    await stream.FlushAsync(CT);
                }
                Assert.Equal(bytes, await File.ReadAllBytesAsync(source, CT));
                Assert.NotEqual(bytes[0], (await File.ReadAllBytesAsync(copy, CT))[0]);
                return;
            }
            finally
            {
                if (Directory.Exists(work)) Directory.Delete(work, recursive: true);
            }
        }
        // No clone-capable volume on this machine: the platform clone path was not exercised.
    }

    // The case-insensitivity itself is Windows-only; the shared rule is asserted through the
    // comparer PathBoundary uses, which is the one the materializer compared with.
    [Fact]
    public void BoundaryComparison_FollowsThePlatformCaseRule()
    {
        var same = PathBoundary.IsWithin("/data/Cache", "/data/cache");
        if (OperatingSystem.IsWindows()) Assert.True(same);
        else Assert.False(same);
    }

    // A reflink volume is probed outside /tmp first: /tmp may be tmpfs.
    private static IEnumerable<string> CloneCandidates() =>
        OperatingSystem.IsWindows()
            ? [Path.GetTempPath()]
            : [Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), Path.GetTempPath()];
}