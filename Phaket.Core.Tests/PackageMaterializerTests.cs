using System.Security.Cryptography;
using Phaket.Core.Execution;
using Phaket.Core.Omrl;

namespace Phaket.Core.Tests;

// PAK-146 review, contract change: materialization is temporarily disabled (fail closed). Every
// entry point refuses before it resolves a path, creates a directory, reads the source for
// copying, copies a byte or deletes anything - no staging tree is left for a later cleanup, and
// no existing tree or sibling is adopted, replaced or removed. The clone helper itself (a raw
// FICLONE/FSCTL into a destination the test owns) is unaffected and still checked where the
// volume answers.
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

    private async Task<PhaketException> Refused(string source, string target, FakeCloner cloner,
        Func<string, long>? freeBytes = null)
    {
        var error = await Assert.ThrowsAsync<PhaketException>(() => PackageMaterializer.MaterializeAsync(
            source, target, null, cloner, CT, freeBytes));
        Assert.Equal(PackageMaterializer.DisabledCode, error.Error.Code);
        return error;
    }

    [Fact]
    public async Task EveryMaterialization_IsRefusedAndWritesNothing()
    {
        var cache = CreateCache();
        // Every directory of the tree as it is now: the refusal must not add one.
        var directories = Directory.GetDirectories(root, "*", SearchOption.AllDirectories).Order(StringComparer.Ordinal).ToArray();
        var files = Directory.GetFiles(root, "*", SearchOption.AllDirectories).Order(StringComparer.Ordinal).ToArray();
        var before = TreeBytes(cache);
        var target = Path.Combine(root, "pkg");
        var cloner = new FakeCloner(probe: true, clone: (s, d) => { File.Copy(s, d); return true; });

        await Refused(cache, target, cloner);

        Assert.Equal(before, TreeBytes(cache));
        Assert.Equal(0, cloner.Probes);
        Assert.Equal(0, cloner.Clones);
        Assert.False(Directory.Exists(target), "the refusal happens before the parent is created");
        Assert.Equal(directories, Directory.GetDirectories(root, "*", SearchOption.AllDirectories).Order(StringComparer.Ordinal).ToArray());
        Assert.Equal(files, Directory.GetFiles(root, "*", SearchOption.AllDirectories).Order(StringComparer.Ordinal).ToArray());
    }

    // Polish first, English always present (AGENTS.md), and the wording in Core's own resources for
    // this code: a refusal, not a cause of a missing package. Both hosts say it through
    // LocalizedMessage, so a code without a template would show the raw code to the user.
    [Fact]
    public void Refusal_CarriesTheDisabledCodeAndAPath()
    {
        var error = PackageMaterializer.Disabled("/tmp/pakhet-not-created");
        var polish = error.LocalizedMessage("pl-PL");
        var english = error.LocalizedMessage("en");

        Assert.Equal(PackageMaterializer.DisabledCode, error.Error.Code);
        Assert.Equal("/tmp/pakhet-not-created", error.Error.Parameters["path"]);
        Assert.NotEqual(PackageMaterializer.DisabledCode, polish);
        Assert.NotEqual(PackageMaterializer.DisabledCode, english);
        Assert.NotEqual(polish, english);
        Assert.StartsWith("Przygotowanie paczki jest tymczasowo wyłączone", polish, StringComparison.Ordinal);
        Assert.Contains("nothing", english, StringComparison.Ordinal);
    }

    // A tree already at the target (someone else's, with a canary) is not replaced, adopted or
    // deleted, and no staging sibling appears beside it.
    [Fact]
    public async Task ExistingTargetWithCanary_IsNeverTouched()
    {
        var cache = CreateCache();
        var target = Path.Combine(root, "pkg");
        Directory.CreateDirectory(target);
        var canary = Path.Combine(target, "previous.txt");
        File.WriteAllText(canary, "old");
        var before = Text(target);

        await Refused(cache, target, new FakeCloner(probe: true));

        Assert.Equal("old", File.ReadAllText(canary));
        Assert.Equal(before, Text(target));
        Assert.Equal(["previous.txt"], Directory.GetFiles(target).Select(Path.GetFileName));
        Assert.Empty(Directory.GetDirectories(root, "." + Path.GetFileName(target) + PackageMaterializer.StagingSuffix + "*"));
    }

    // A leftover staging name (this code's old scheme, a journal, a "<target>.partial") beside the
    // target is neither read, restored, completed nor removed: its content is proof of nothing.
    [Fact]
    public async Task LeftoversAndJournals_BesideTheTarget_AreNeitherRestoredNorDeleted()
    {
        var cache = CreateCache();
        var target = Path.Combine(root, "pkg");
        Directory.CreateDirectory(root);
        var leftovers = new[]
        {
            target + PackageMaterializer.PartialSuffix,
            target + PackageMaterializer.JournalSuffix,
            Path.Combine(root, "." + Path.GetFileName(target) + PackageMaterializer.StagingSuffix + "old"),
        };
        foreach (var leftover in leftovers)
        {
            Directory.CreateDirectory(leftover);
            File.WriteAllText(Path.Combine(leftover, "keep.txt"), "someone else's folder");
        }
        var before = leftovers.Select(Text).ToArray();

        await Refused(cache, target, new FakeCloner(probe: true));

        Assert.Equal(before, leftovers.Select(Text).ToArray());
        Assert.All(leftovers, path => Assert.True(Directory.Exists(path)));
        Assert.False(Directory.Exists(target));
    }

    // A partial tree swapped in at the staging name while a copy would run: the refusal never gets
    // there, so the swapped name keeps its content.
    [Fact]
    public async Task SwappedPartial_IsNotDeletedByAnyCleanup()
    {
        var cache = CreateCache();
        var target = Path.Combine(root, "pkg");
        Directory.CreateDirectory(root);
        var swapped = Path.Combine(root, "." + Path.GetFileName(target) + PackageMaterializer.StagingSuffix + "swapped");
        Directory.CreateDirectory(Path.Combine(swapped, "nested"));
        File.WriteAllText(Path.Combine(swapped, "nested", "keep.txt"), "not ours");

        var error = PackageMaterializer.Disabled(target);
        await Refused(cache, target, new FakeCloner(probe: true));

        Assert.Equal(PackageMaterializer.DisabledCode, error.Error.Code);
        Assert.Equal("not ours", File.ReadAllText(Path.Combine(swapped, "nested", "keep.txt")));
    }

    // Cancellation cannot reach a copy: there is none. The refusal is the same answer, so the
    // caller's own cancellation message stays the one the user sees.
    [Fact]
    public async Task CancelledRequest_IsRefusedTheSameWayAndLeavesNothing()
    {
        var cache = CreateCache();
        var target = Path.Combine(root, "pkg");
        var cloner = new FakeCloner(probe: true);
        using var cancelled = new CancellationTokenSource();
        await cancelled.CancelAsync();

        var directories = Directory.GetDirectories(root, "*", SearchOption.AllDirectories).Order(StringComparer.Ordinal).ToArray();
        var error = await Assert.ThrowsAsync<PhaketException>(() =>
            PackageMaterializer.MaterializeAsync(cache, target, null, cloner, cancelled.Token));

        Assert.Equal(PackageMaterializer.DisabledCode, error.Error.Code);
        Assert.Equal(0, cloner.Probes);
        Assert.False(Directory.Exists(target));
        Assert.Equal(directories, Directory.GetDirectories(root, "*", SearchOption.AllDirectories).Order(StringComparer.Ordinal).ToArray());
    }

    // The disk-full refusal is not reached either: a lying free-space reading changes nothing.
    [Fact]
    public async Task InsufficientSpace_IsNotEvenReached()
    {
        var cache = CreateCache();
        var target = Path.Combine(root, "pkg");
        var cloner = new FakeCloner(probe: true);

        await Refused(cache, target, cloner, freeBytes: _ => 0);

        Assert.Equal(0, cloner.Clones);
        Assert.False(Directory.Exists(target));
    }

    // The cache itself is never written: a target that is an alias of the source is refused by the
    // same guard, without resolving either path.
    [Fact]
    public async Task SourceAndTargetAliases_AreRefusedWithoutResolving()
    {
        var cache = CreateCache();
        var alias = Path.Combine(root, "alias-of-cache");
        Directory.CreateSymbolicLink(alias, cache);
        var before = TreeBytes(cache);

        await Refused(cache, alias, new FakeCloner(probe: true));
        await Refused(alias, Path.Combine(cache, "nested"), new FakeCloner(probe: true));

        Assert.Equal(before, TreeBytes(cache));
        Assert.False(Directory.Exists(Path.Combine(cache, "nested")));
    }

    // The single-file entry the executor goes through (BareTree.CopyOne -> here) is refused too:
    // it would write into a tree that already exists, which is the same path decision.
    [Fact]
    public void CopyOne_IsRefusedAndCreatesNoDirectory()
    {
        var cache = CreateCache();
        var destination = Path.Combine(root, "tree", "dir", "copy.bin");

        var error = Assert.Throws<PhaketException>(() =>
            PackageMaterializer.CopyOne(Path.Combine(cache, "Among Us.exe"), destination));

        Assert.Equal(PackageMaterializer.DisabledCode, error.Error.Code);
        Assert.Equal(destination, error.Error.Parameters["path"]);
        Assert.False(Directory.Exists(Path.Combine(root, "tree")));
        Assert.Equal("Among Us.exe", Path.GetFileName(Path.Combine(cache, "Among Us.exe")));
        Assert.NotEmpty(File.ReadAllText(Path.Combine(cache, "Among Us.exe"))); // the source is untouched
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