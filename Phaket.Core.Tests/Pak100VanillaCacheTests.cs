using Phaket.Core.Domain;
using Phaket.Core.Execution;
using Phaket.Core.Mods;
using Phaket.Core.Omrl;

namespace Phaket.Core.Tests;

// PAK-100: the vanilla cache is one per user, game, store and version instead of one per
// mod package, so two full packages no longer download the same base game twice. The
// trust rules stay: exact store+version+manifest is not enough — the content must still
// hash to what was fetched, or the entry is discarded and fetched again.
public sealed class Pak100VanillaCacheTests
{
    private static GameDefinition AmongUs => GameDefinitionLoader.LoadYaml(
        File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "definitions", "games", "among-us.yaml")));

    private sealed class CountedSource : IBaseGameSource
    {
        public int Calls;
        public string? LastStore;
        public string? FirstVersion;
        public string LastVersion = "";
        public string? LastManifest;

        public Task<BaseGamePrepareResult> TryPrepareAsync(string store, string version, string? manifestId,
            string targetDirectory, CancellationToken ct = default, string? depotId = null)
        {
            Calls++;
            LastStore = store;
            FirstVersion ??= version;
            LastVersion = version;
            LastManifest = manifestId;
            Directory.CreateDirectory(Path.Combine(targetDirectory, "Among Us_Data"));
            File.WriteAllText(Path.Combine(targetDirectory, "Among Us.exe"), $"vanilla-{store}-{version}");
            File.WriteAllText(Path.Combine(targetDirectory, "Among Us_Data", "sharedassets0.assets"), "assets");
            return Task.FromResult(BaseGamePrepareResult.Ok);
        }
    }

    private static byte[] Zip(params (string Name, byte[] Content)[] entries)
    {
        using var buffer = new MemoryStream();
        using (var zip = new System.IO.Compression.ZipArchive(buffer, System.IO.Compression.ZipArchiveMode.Create, leaveOpen: true))
            foreach (var (name, content) in entries)
            {
                using var stream = zip.CreateEntry(name).Open();
                stream.Write(content);
            }
        return buffer.ToArray();
    }

    private sealed class Fixture : IDisposable
    {
        public string Root { get; } = Directory.CreateTempSubdirectory("pak100-cache-").FullName;
        public string Cache => Path.Combine(Root, "cache");
        // The same loader/mod structures the Town of Us pipeline test uses.
        public byte[] Loader { get; } = Zip(
            ("BepInExPack_AmongUs/winhttp.dll", "doorstop"u8.ToArray()),
            ("BepInExPack_AmongUs/BepInEx/core/BepInEx.Unity.IL2CPP.dll", "core"u8.ToArray()));
        public byte[] Tou { get; } = Zip(
            ("TouMira/BepInEx/plugins/TownOfUsMira.dll", "tou-plugin"u8.ToArray()),
            ("TouMira/BepInEx/plugins/MiraAPI.dll", "mira-api"u8.ToArray()));
        public CountedSource Source { get; } = new();

        public Fixture()
        {
            foreach (var name in new[] { "game-a", "game-b" })
                File.WriteAllText(Path.Combine(Directory.CreateDirectory(Path.Combine(Root, name)).FullName, "Among Us.exe"), "sandbox");
        }

        // One "mod package": its own package/staging/profile/state roots, like two full mods.
        // The cache fill is a fetch (rendered as a provider), so a package may only run against
        // an entry that exists: PAK-146 review made the modpack execution cache-only.
        public ExecutionJournal Provision(string name, string version)
        {
            FillCache(version);
            return ProvisionCacheOnly(name, version);
        }

        // The package run itself: the modpack's own context, cache-only. A missing or changed
        // entry is refused by the executor — this call never fetches.
        public ExecutionJournal ProvisionCacheOnly(string name, string version) =>
            Run(name, version, null, PlanExecutionContext.CacheOnlyProvision);

        // The executor's ordinary fetch, as a host that fetches renders it (not a package).
        public ExecutionJournal Fetch(string name, string version) => Run(name, version, null, null);

        public ExecutionJournal Run(string name, string version, IBaseGameSource? source, string? policy)
        {
            var recipe = Recipe(version);
            var package = PackageFor(recipe, name);
            var profile = Directory.CreateDirectory(Path.Combine(Root, "profiles", name)).FullName;
            var staging = Directory.CreateDirectory(Path.Combine(Root, "staging", name)).FullName;
            var game = Path.GetFullPath(Path.Combine(Root, name));
            var plan = OperationPlanner.Plan(recipe, new PlannerContext("i", "p", game, profile, staging, package,
                AmongUs, Facts(version), VanillaCacheRoot: Cache));
            var context = new PlanExecutionContext(game, profile, staging, package, AmongUs, recipe.Id, "p",
                Path.Combine(Root, "state", name), source ?? Source, VanillaCacheRoot: Cache, ProvisionPolicy: policy);
            var executor = new PlanExecutor(context);
            return executor.Execute(plan, executor.Approve(plan));
        }

        // The entry as a hosted fetch leaves it: content, then the marker.
        public void FillCache(string version)
        {
            var entry = Entry(version);
            if (Directory.Exists(entry)) return;
            Directory.CreateDirectory(Path.Combine(entry, "Among Us_Data"));
            File.WriteAllText(Path.Combine(entry, "Among Us.exe"), $"vanilla-steam-{version}");
            File.WriteAllText(Path.Combine(entry, "Among Us_Data", "sharedassets0.assets"), "assets");
            VanillaCache.WriteMarker(entry, new VanillaCacheMarker("steam", version, null, "test", DateTimeOffset.UtcNow));
        }

        // The shipped full-package recipe: provisions the pinned vanilla and merges its tree.
        // Package sources and digests are dropped: the fixture zips stand in for the real
        // artifacts' STRUCTURE, not their bytes (same as the Town of Us pipeline test).
        public static Recipe Recipe(string version)
        {
            var shipped = RecipeParser.ParseYaml(File.ReadAllText(
                Path.Combine(Phaket.Core.Recipes.RecipeLibrary.Directory, "among-us-tou-mira-1.7.3.yaml")));
            return shipped with
            {
                Target = shipped.Target with { Constraints = new TargetConstraints { GameVersion = "=" + version } },
                // The other game version has its own provision target.
                Steps = shipped.Steps.Select(step => step.Use != "game.provision" ? step : step with
                {
                    With = step.With.Select(kv => kv.Key == "version"
                        ? new KeyValuePair<string, System.Text.Json.JsonElement>(kv.Key,
                            System.Text.Json.JsonSerializer.SerializeToElement(version))
                        : kv).ToDictionary(kv => kv.Key, kv => kv.Value),
                }).ToArray(),
                Artifacts = shipped.Artifacts
                    .Select(a => a with { Source = $"package://{a.Id}.zip", Sha256 = null, SizeBytes = null }).ToArray(),
                Verify = shipped.Verify.Select(v => v with
                {
                    With = v.With.Where(kv => kv.Key != "sha256").ToDictionary(kv => kv.Key, kv => kv.Value),
                }).ToArray(),
            };
        }

        public static PlanFacts Facts(string version) => new("linux", "steam", version, OperationCatalog.Capabilities,
            _ => false, Arch: "x86", BuildId: 24302054);

        // The planner checks the archives at plan time: they stand in for the downloaded ones.
        public string PackageFor(Recipe recipe, string name)
        {
            var package = Package(name);
            foreach (var artifact in recipe.Artifacts)
                File.WriteAllBytes(Path.Combine(package, artifact.Id + ".zip"),
                    artifact.Id.StartsWith("loader", StringComparison.Ordinal) ? Loader : Tou);
            return package;
        }

        public string Package(string name) => Directory.CreateDirectory(Path.Combine(Root, "pkgs", name)).FullName;

        public string Entry(string version) => VanillaCache.DirectoryFor(Cache, AmongUs.Slug, "steam", version);

        public void Dispose() => Directory.Delete(Root, recursive: true);
    }

    // The cache decision on its own: a package with local artifacts never needs a network
    // download, so RequiresDownload here reflects only the shared vanilla entry.
    private static OperationPlan Plan(Fixture fixture, string version, string package) => OperationPlanner.Plan(
        Fixture.Recipe(version), new PlannerContext("i", "p", Path.Combine(fixture.Root, package),
            Path.Combine(fixture.Root, "profiles", package), Path.Combine(fixture.Root, "staging", package),
            fixture.Package(package), AmongUs, Fixture.Facts(version), VanillaCacheRoot: fixture.Cache));

    // The first package fetches the pinned build once; the second of the same game+version is a
    // cache hit that reaches no source, and neither game root receives Phaket metadata.
    [Fact]
    public void SecondPackageOfTheSameGameAndVersionReusesTheSharedCache()
    {
        using var fixture = new Fixture();
        fixture.PackageFor(Fixture.Recipe("2026.8.18"), "game-b");
        Assert.True(Plan(fixture, "2026.8.18", "game-b").RequiresDownload);
        Assert.Equal(JournalState.Completed, fixture.Fetch("game-a", "2026.8.18").State);
        Assert.False(Plan(fixture, "2026.8.18", "game-b").RequiresDownload);

        Assert.Equal(JournalState.Completed, fixture.ProvisionCacheOnly("game-b", "2026.8.18").State);
        Assert.Equal(1, fixture.Source.Calls); // the second package reached no source at all
        Assert.True(File.Exists(Path.Combine(fixture.Root, "game-b", "Among Us.exe")));
        foreach (var game in new[] { "game-a", "game-b" })
        {
            Assert.False(File.Exists(Path.Combine(fixture.Root, game, VanillaCache.MarkerFileName)));
            Assert.False(File.Exists(Path.Combine(fixture.Root, game, VanillaCache.HashFileName)));
        }
        var journal = PlanExecutor.LoadJournal(Path.Combine(fixture.Root, "profiles", "game-b"))!;
        var plannedWrites = journal.Entries.SelectMany(entry => entry.CreatedFiles ?? []).ToArray();
        Assert.Contains(plannedWrites, path => Path.GetFileName(path) == "Among Us.exe");
        Assert.DoesNotContain(plannedWrites, path => Path.GetFileName(path) is VanillaCache.MarkerFileName or VanillaCache.HashFileName);
        Assert.Equal(VanillaCache.ComputeTreeHash(fixture.Entry("2026.8.18")), VanillaCache.ReadTreeHash(fixture.Entry("2026.8.18")));
    }

    // Every version keeps its own entry: the cached one answers nothing for another version.
    [Fact]
    public void DifferentVersionsAreDifferentEntries()
    {
        using var fixture = new Fixture();
        Assert.NotEqual(fixture.Entry("2026.8.18"), fixture.Entry("2026.9.29"));
        fixture.PackageFor(Fixture.Recipe("2026.8.18"), "game-a");
        Assert.Equal(JournalState.Completed, fixture.Fetch("game-a", "2026.8.18").State);
        fixture.PackageFor(Fixture.Recipe("2026.9.29"), "game-b");
        Assert.True(Plan(fixture, "2026.9.29", "game-b").RequiresDownload);

        Assert.Equal(JournalState.Completed, fixture.Fetch("game-b", "2026.9.29").State);
        Assert.Equal(2, fixture.Source.Calls);
        Assert.True(Directory.Exists(fixture.Entry("2026.9.29")));
    }

    // A damaged entry reads as "not cached", so the planner asks for a download again; the fetch
    // runs but its publication never replaces the occupied key, so the run is refused, the damaged
    // tree stays byte-identical (nothing silently corrected, nothing lost) and no game file lands.
    [Fact]
    public void CorruptedEntryIsRefusedAndFetchedAgain()
    {
        using var fixture = new Fixture();
        fixture.FillCache("2026.8.18");
        File.WriteAllText(Path.Combine(fixture.Entry("2026.8.18"), "Among Us.exe"), "tampered");
        var entryBefore = Snapshot(fixture.Entry("2026.8.18"));
        fixture.PackageFor(Fixture.Recipe("2026.8.18"), "game-b");

        Assert.True(Plan(fixture, "2026.8.18", "game-b").RequiresDownload);
        var error = Assert.Throws<PhaketException>(() => fixture.Fetch("game-b", "2026.8.18"));

        Assert.Equal(ErrorCodes.ValidationFailed, error.Error.Code);
        Assert.Equal(entryBefore, Snapshot(fixture.Entry("2026.8.18")));
        Assert.Equal("tampered", File.ReadAllText(Path.Combine(fixture.Entry("2026.8.18"), "Among Us.exe")));
        Assert.False(Directory.Exists(Path.Combine(fixture.Root, "game-b", "BepInEx")));
    }

    // Two packages of the same game+version provision from one verified entry at the same time:
    // neither reaches a source and the shared entry is not fetched, replaced or mutated.
    [Fact]
    public async Task ParallelPackagesReuseTheSharedEntryWithoutAFetch()
    {
        using var fixture = new Fixture();
        fixture.FillCache("2026.8.18");
        fixture.PackageFor(Fixture.Recipe("2026.8.18"), "game-b");
        Assert.False(Plan(fixture, "2026.8.18", "game-b").RequiresDownload);
        var entry = fixture.Entry("2026.8.18");
        var before = Snapshot(entry);
        var journals = await Task.WhenAll(
            Task.Run(() => fixture.ProvisionCacheOnly("game-a", "2026.8.18")),
            Task.Run(() => fixture.ProvisionCacheOnly("game-b", "2026.8.18")));

        Assert.All(journals, journal => Assert.Equal(JournalState.Completed, journal.State));
        Assert.Equal(0, fixture.Source.Calls);
        Assert.Equal(before, Snapshot(entry));
        Assert.True(File.Exists(Path.Combine(fixture.Root, "game-a", "Among Us.exe")));
        Assert.True(File.Exists(Path.Combine(fixture.Root, "game-b", "Among Us.exe")));
    }

    // PAK-146 review: an installation that sits inside the vanilla cache, or a cache nested inside
    // the installation, is refused before ANY mutation — whatever the cache state. The promotion
    // replaces an entry with Directory.Delete(recursive), so a corrupt or empty entry overlapping
    // the game root would delete the user's files; a valid one would ship the tree's mods as the
    // base game. Both directions are covered here; the guards used to run only for a valid cache.
    [Theory]
    [InlineData("valid")]
    [InlineData("empty")]
    [InlineData("corrupt")]
    public void InstallationInsideTheCacheIsRefusedBeforeAnyWrite(string cacheState)
    {
        using var fixture = new Fixture();
        // The game root is a subtree of the per-version cache entry: the promotion would delete it.
        var entry = VanillaCache.DirectoryFor(fixture.Cache, AmongUs.Slug, "steam", "2026.8.18");
        Directory.CreateDirectory(entry);
        var game = Path.GetFullPath(Path.Combine(entry, "install"));
        Directory.CreateDirectory(game);
        File.WriteAllText(Path.Combine(game, "user-save.dat"), "the user's own file");
        SeedCache(entry, cacheState, "vanilla");
        var before = Snapshot(entry);

        // PAK-146 review: with the copy refused, the provision gate answers before the overlap
        // guard; the vector still shows the run stops and neither tree is mutated.
        AssertGuardRefusal(ProvisionRefused(fixture, game, fixture.Cache, "inside-cache"));

        // Nothing was fetched, nothing deleted, no file added or changed under either tree.
        Assert.Equal(0, fixture.Source.Calls);
        Assert.Equal(before, Snapshot(entry));
        Assert.Equal("the user's own file", File.ReadAllText(Path.Combine(game, "user-save.dat")));
        Assert.Empty(Directory.GetFiles(Path.Combine(fixture.Cache), "*.partial-*", SearchOption.AllDirectories));
    }

    // The reverse: the cache root lives inside the installation (e.g. a user points the cache at a
    // subfolder of their game). The copy would write into the tree it reads and the mods there would
    // be hashed as vanilla, and a promotion would delete that subtree.
    [Theory]
    [InlineData("valid")]
    [InlineData("empty")]
    [InlineData("corrupt")]
    public void CacheInsideTheGameRootIsRefusedBeforeAnyWrite(string cacheState)
    {
        using var fixture = new Fixture();
        var game = Path.GetFullPath(Path.Combine(fixture.Root, "game-a"));
        Directory.CreateDirectory(game);
        File.WriteAllText(Path.Combine(game, "user-save.dat"), "the user's own file");
        var nestedCache = Path.Combine(game, "vanilla-cache");
        var entry = VanillaCache.DirectoryFor(nestedCache, AmongUs.Slug, "steam", "2026.8.18");
        Directory.CreateDirectory(entry);
        SeedCache(entry, cacheState, "vanilla");
        var before = Snapshot(game);

        var error = ProvisionRefused(fixture, game, nestedCache, "nested");
        // PAK-146 review: with the copy refused, the provision gate answers before the overlap
        // guard for every state; the vector still shows the run stops and nothing is mutated.
        AssertGuardRefusal(error);
        Assert.Equal(0, fixture.Source.Calls);
        // The whole installation — user file included — is byte-identical: no fetch, no promotion.
        Assert.Equal(before, Snapshot(game));
        Assert.False(File.Exists(Path.Combine(game, "BepInEx", "plugins", "TownOfUsMira.dll")));
        Assert.False(File.Exists(Path.Combine(Path.Combine(fixture.Root, "staging", "nested"), "Among Us.exe")));
    }

    // A link makes a disjoint-lexical cache resolve into the installation (or the reverse), which a
    // plain GetFullPath comparison misses: the resolved forms must be compared too.
    [Fact]
    public void CacheReachingTheGameRootThroughALinkIsRefused()
    {
        if (OperatingSystem.IsWindows()) return; // links need privileges on Windows
        using var fixture = new Fixture();
        var game = Path.GetFullPath(Path.Combine(fixture.Root, "game-a"));
        Directory.CreateDirectory(game);
        File.WriteAllText(Path.Combine(game, "user-save.dat"), "the user's own file");
        // cache -> a directory inside the game root, so the entry path resolves into the game tree.
        var realCache = Directory.CreateDirectory(Path.Combine(game, "real-cache")).FullName;
        var linkCache = Path.Combine(fixture.Root, "linked-cache");
        Directory.CreateSymbolicLink(linkCache, realCache);
        // A TRUSTED entry at the linked key: a missing one is refused earlier (the provision gate),
        // which would make this vector say nothing about the overlap guard.
        SeedCache(VanillaCache.DirectoryFor(linkCache, AmongUs.Slug, "steam", "2026.8.18"), "valid", "vanilla");
        var before = Snapshot(game);

        // The provision gate answers first for a trusted entry too (CopyOne is refused), so the
        // code is that one and not a boundary error - and the game tree (entry included) stays.
        var error = ProvisionRefused(fixture, game, linkCache, "linked");
        AssertGuardRefusal(error);
        Assert.Equal(0, fixture.Source.Calls);
        Assert.Equal(before, Snapshot(game));
    }

    // PAK-146 review, indirect links: the cache is lexical — under no link at all — while the game
    // root is a subtree of an entry of that very cache, reached through a linked ancestor. The old
    // check resolved only the deepest existing component, so the ordinary `install` directory kept
    // its name and the overlap was invisible; the promotion would have deleted the user's game.
    [Theory]
    [InlineData("game")]
    [InlineData("cache")]
    public void GameRootHiddenUnderALinkedAncestorIsRefusedBeforeAnyWrite(string linkOn)
    {
        using var fixture = new Fixture();
        var real = Path.GetFullPath(Path.Combine(fixture.Root, "real-" + linkOn));
        var link = Path.Combine(fixture.Root, linkOn);
        if (!TryLink(link, real)) return;
        // The cache and its entry live under `real-*`; one side reaches them under the link name.
        var cache = linkOn == "cache" ? Path.Combine(link, "cache") : Path.Combine(real, "cache");
        var game = linkOn == "game" ? Path.Combine(link, "game-a") : Path.Combine(real, "game-a");
        var entry = VanillaCache.DirectoryFor(cache, AmongUs.Slug, "steam", "2026.8.18");
        Directory.CreateDirectory(game);
        File.WriteAllText(Path.Combine(game, "user-save.dat"), "the user's own file");
        // A TRUSTED entry, so the overlap guards are what answer (an untrusted/missing one is
        // refused by the provision gate first).
        SeedCache(entry, "valid", "vanilla");
        // The nesting is ORDINARY directories below the linked ancestor; only the ancestor is a
        // link. Resolving the deepest existing component alone leaves `install`/`vanilla-cache`
        // with their lexical names, and the old guard never saw the overlap at all.
        var nested = Path.Combine(entry, "install");
        Directory.CreateDirectory(nested);
        File.Move(Path.Combine(game, "user-save.dat"), Path.Combine(nested, "user-save.dat"));
        game = nested;
        var before = Snapshot(real);

        var error = ProvisionRefused(fixture, game, cache, "indirect-" + linkOn);
        // PAK-146 review: with the copy refused, a plan is refused at the gate before the overlap
        // guard runs, so this vector can no longer reach it; the overlap assertion is that the
        // user's file and the tree are untouched either way.
        AssertGuardRefusal(error);
        Assert.Equal(0, fixture.Source.Calls);
        Assert.Equal(before, Snapshot(real));
        Assert.Equal("the user's own file", File.ReadAllText(Path.Combine(nested, "user-save.dat")));
        Assert.Empty(Directory.GetFiles(real, "*.partial-*", SearchOption.AllDirectories));
    }

    // PAK-146 review, both directions through one link, with a TRUSTED entry already in place: the
    // promise "refused before ANY mutation — whatever the cache state" must also hold here. A
    // promotion would Directory.Delete() the entry the game root was made a subtree of.
    [Theory]
    [InlineData("game")]
    [InlineData("cache")]
    public void LinkedOverlapIsRefusedEvenWithATrustedEntry(string linkOn)
    {
        using var fixture = new Fixture();
        var real = Path.GetFullPath(Path.Combine(fixture.Root, "real-" + linkOn));
        var link = Path.Combine(fixture.Root, linkOn);
        if (!TryLink(link, real)) return;
        var cache = linkOn == "cache" ? Path.Combine(link, "cache") : Path.Combine(real, "cache");
        var entry = VanillaCache.DirectoryFor(cache, AmongUs.Slug, "steam", "2026.8.18");
        SeedCache(entry, "valid", "vanilla");
        var game = Path.GetFullPath(Path.Combine(entry, "install"));
        Directory.CreateDirectory(game);
        File.WriteAllText(Path.Combine(game, "user-save.dat"), "the user's own file");
        var before = Snapshot(real);

        var error = ProvisionRefused(fixture, game, cache, "trusted-" + linkOn);
        // PAK-146 review: the provision gate answers before the overlap guard while the copy is
        // refused; the entry is still never deleted and the user's file untouched.
        AssertGuardRefusal(error);
        Assert.Equal(0, fixture.Source.Calls);
        Assert.Equal(before, Snapshot(real)); // the entry itself is kept, never deleted
    }

    // PAK-146 review: an occupied cache key is NEVER replaced, whatever its state — it used to be
    // deleted recursively and refilled by the fetch. Only the failed fetch's error is reported; the
    // damaged tree survives byte-identical, nothing was fetched, and no game file was written.
    [Fact]
    public void OccupiedCorruptCacheKeyIsNeverRemovedByTheExecutor()
    {
        using var fixture = new Fixture();
        var entry = fixture.Entry("2026.8.18");
        Directory.CreateDirectory(entry);
        SeedCache(entry, "corrupt", "vanilla");
        var before = Snapshot(entry);
        var game = Path.GetFullPath(Path.Combine(fixture.Root, "game-a"));
        File.WriteAllText(Path.Combine(game, "user-save.dat"), "the user's own file");
        var gameBefore = Snapshot(game);

        var error = ProvisionRefused(fixture, game, fixture.Cache, "occupied");

        // Hosts render a localized failure; what matters is that the run ends instead of shipping.
        // PAK-146 review: the provision is refused before any cache decision (no source is reached
        // at all); the damaged entry is left byte-identical.
        AssertGuardRefusal(error);
        Assert.Equal(0, fixture.Source.Calls);
        Assert.Equal(before, Snapshot(entry));
        Assert.Equal(gameBefore, Snapshot(game));
        Assert.Empty(Directory.GetFiles(fixture.Cache, "*.partial-*", SearchOption.AllDirectories));
        Assert.False(Directory.Exists(Path.Combine(game, "BepInEx")));
    }

    // The reverse direction with the cache's whole lexical path existing: the cache is a sibling
    // of the game, but one component of it is a link into the GAME root, so the entry the
    // executor names is really a subtree of the installation. Without a walk of every existing
    // component this reads as two disjoint directories, and a promotion would delete the game.
    [Fact]
    public void TrustedCacheEntryReachedThroughALinkIntoTheGameIsRefused()
    {
        using var fixture = new Fixture();
        var game = Path.GetFullPath(Path.Combine(fixture.Root, "game-a"));
        Directory.CreateDirectory(Path.Combine(game, "install"));
        File.WriteAllText(Path.Combine(game, "install", "user-save.dat"), "the user's own file");
        // The cache path walks `sub` -> `link` -> the game root, and is entirely existing.
        var cache = Directory.CreateDirectory(Path.Combine(fixture.Root, "cache")).FullName;
        Directory.CreateDirectory(Path.Combine(cache, "sub"));
        Directory.CreateSymbolicLink(Path.Combine(cache, "sub", "link"), game);
        var cacheRoot = Path.Combine(cache, "sub", "link", "sub");
        var entry = VanillaCache.DirectoryFor(cacheRoot, AmongUs.Slug, "steam", "2026.8.18");
        // The key exists on the real path (inside the game) and through the link alike.
        Directory.CreateDirectory(entry);
        SeedCache(entry, "valid", "vanilla");
        var before = Snapshot(game);

        // With the copy refused, the provision gate answers before the overlap guard runs; what
        // this vector can still show is that the run stops and the game subtree stays untouched.
        AssertGuardRefusal(ProvisionRefused(fixture, game, cacheRoot, "linked-in"));
        Assert.Equal(0, fixture.Source.Calls);
        Assert.Equal(before, Snapshot(game));
    }

    // The same shape without a link - a plain directory in the chain - must stay accepted: the
    // guard may not turn into "any path is suspicious".
    [Fact]
    public void OrdinaryDisjointTreesStillProvision()
    {
        using var fixture = new Fixture();
        Assert.Equal(JournalState.Completed, fixture.Fetch("game-a", "2026.8.18").State);
        Assert.Equal(1, fixture.Source.Calls);
        Assert.True(File.Exists(Path.Combine(fixture.Root, "game-a", "Among Us.exe")));
        Assert.NotNull(VanillaCache.ReadMarker(fixture.Entry("2026.8.18")));
    }

    // Creates the directories and the link; false where links are unavailable (Windows without
    // developer mode, some CI filesystems), so the vector is skipped out loud instead of passing.
    private static bool TryLink(string link, string target)
    {
        try
        {
            Directory.CreateDirectory(target);
            Directory.CreateSymbolicLink(link, target);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or PlatformNotSupportedException)
        {
            Assert.Skip($"directory links unavailable here ({ex.GetType().Name}): {ex.Message}");
            return false;
        }
    }

    // The executor's own guards refuse an overlap, a link or an untrusted entry with a boundary
    // code - never the old "disabled" answer and never a silent success.
    private static void AssertGuardRefusal(PhaketException error) =>
        Assert.Contains(error.Error.Code, new[] { ErrorCodes.ArtifactMissing, ErrorCodes.PathOutOfBounds, ErrorCodes.ValidationFailed });

    // Runs the shipped provision recipe against one game root + cache root and returns the refusal.
    // Any other outcome (a silent success or a different error) fails the caller's assertions.
    private static PhaketException ProvisionRefused(Fixture fixture, string game, string cacheRoot, string name)
    {
        fixture.PackageFor(Fixture.Recipe("2026.8.18"), name);
        var recipe = Fixture.Recipe("2026.8.18");
        var source = fixture.Source;
        var context = new PlanExecutionContext(game, Path.Combine(fixture.Root, "profiles", name),
            Path.Combine(fixture.Root, "staging", name), fixture.Package(name), AmongUs, recipe.Id, "p",
            Path.Combine(fixture.Root, "state", name), source, VanillaCacheRoot: cacheRoot,
            ProvisionPolicy: PlanExecutionContext.CacheOnlyProvision);
        var plan = OperationPlanner.Plan(recipe, new PlannerContext("i", "p", game,
            context.ProfileRoot, context.StagingRoot, context.PackageRoot, AmongUs, Fixture.Facts("2026.8.18"),
            VanillaCacheRoot: cacheRoot));
        var executor = new PlanExecutor(context);
        return Assert.Throws<PhaketException>(() => executor.Execute(plan, executor.Approve(plan), TestContext.Current.CancellationToken));
    }

    // One cache state per theory case: a trusted entry, an empty directory, and an entry whose
    // content no longer matches its recorded hash (exactly what HasCachedVanilla rejects).
    private static void SeedCache(string entry, string state, string seed)
    {
        switch (state)
        {
            case "empty":
                return;
            case "corrupt":
                Directory.CreateDirectory(entry);
                File.WriteAllText(Path.Combine(entry, "Among Us.exe"), "vanilla-" + seed);
                VanillaCache.WriteMarker(entry, new VanillaCacheMarker("steam", "2026.8.18", null, "test", DateTimeOffset.UtcNow));
                File.WriteAllText(Path.Combine(entry, "Among Us.exe"), "tampered");
                return;
            default:
                Directory.CreateDirectory(entry);
                File.WriteAllText(Path.Combine(entry, "Among Us.exe"), "vanilla-" + seed);
                VanillaCache.WriteMarker(entry, new VanillaCacheMarker("steam", "2026.8.18", null, "test", DateTimeOffset.UtcNow));
                return;
        }
    }

    // A cache marker anywhere under root: what a run that really fetched into the cache leaves.
    private static string[] Markers(string root) => Directory.Exists(root)
        ? Directory.GetFiles(root, VanillaCache.MarkerFileName, SearchOption.AllDirectories)
        : [];

    // Relative path -> SHA-256 of every file under the root, so "unchanged" means every byte kept.
    private static Dictionary<string, string> Snapshot(string root) => Directory.Exists(root)
        ? Directory.GetFiles(root, "*", SearchOption.AllDirectories)
            .ToDictionary(file => Path.GetRelativePath(root, file).Replace('\\', '/'),
                file => Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(File.ReadAllBytes(file))))
        : new Dictionary<string, string>();
}
