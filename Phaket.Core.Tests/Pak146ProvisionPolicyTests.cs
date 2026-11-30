using Phaket.Core.Domain;
using Phaket.Core.Execution;
using Phaket.Core.Execution.SaveBackup;
using Phaket.Core.Mods;
using Phaket.Core.Omrl;

namespace Phaket.Core.Tests;

// PAK-146, re-enabled in 0.1: game.provision copies the pinned vanilla from the verified cache into
// the package tree it plans for (never the user's game). 'cache-only' never fetches; the default
// policy fetches a missing entry into staging and publishes it with a no-replace rename. A cache
// entry that is changed, unhashed or holds a link is refused and left exactly as it was.
// Fixtures only: temp trees, no game, no Steam, no network.
public sealed class Pak146ProvisionPolicyTests
{
    private const string Version = "2026.8.18";

    private static GameDefinition AmongUs => GameDefinitionLoader.LoadYaml(
        File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "definitions", "games", "among-us.yaml")));

    private sealed class CountedSource : IBaseGameSource
    {
        public int Calls;

        public Task<BaseGamePrepareResult> TryPrepareAsync(string store, string version, string? manifestId,
            string targetDirectory, CancellationToken ct = default, string? depotId = null)
        {
            Calls++;
            Directory.CreateDirectory(targetDirectory);
            File.WriteAllText(Path.Combine(targetDirectory, "Among Us.exe"), "fetched");
            return Task.FromResult(BaseGamePrepareResult.Ok);
        }
    }

    private sealed class Fixture : IDisposable
    {
        public string Root { get; } = Directory.CreateTempSubdirectory("pak146-policy-").FullName;
        public string Cache => Path.Combine(Root, "cache");
        public string Game => Path.Combine(Root, "game");
        public string Profile => Path.Combine(Root, "profile");
        public string State => Path.Combine(Root, "state");
        // The context the fixture's executors were built from, for assertions on its paths.
        public PlanExecutionContext? Context { get; private set; }
        public string Entry => VanillaCache.DirectoryFor(Cache, AmongUs.Slug, "steam", Version);

        public Fixture()
        {
            Directory.CreateDirectory(Game);
            WriteEntry(Entry, "vanilla");
        }

        // A provision-only plan, as the catalog generator writes it for a full package.
        public OperationPlan Plan() => OperationPlanner.Plan(Recipe(), new PlannerContext("i", "p", Game, Profile,
            Path.Combine(Root, "staging"), Path.Combine(Root, "packages"), AmongUs,
            new PlanFacts(OperatingSystem.IsWindows() ? "windows" : "linux", "steam", Version,
                OperationCatalog.Capabilities, _ => false, Arch: "x86"), VanillaCacheRoot: Cache));

        // A definition with an existing profile save location, so the no-backup assertion is non-vacuous.
        public GameDefinition SavingDefinition() => AmongUs with { SavePaths = ["profile://steam/945360"] };

        public OperationPlan SavingPlan() => OperationPlanner.Plan(Recipe(), new PlannerContext("i", "p", Game, Profile,
            Path.Combine(Root, "staging"), Path.Combine(Root, "packages"), SavingDefinition(),
            new PlanFacts(OperatingSystem.IsWindows() ? "windows" : "linux", "steam", Version,
                OperationCatalog.Capabilities, _ => false, Arch: "x86"), VanillaCacheRoot: Cache));

        public PlanExecutor SavingExecutor(IBaseGameSource source)
        {
            Context = new PlanExecutionContext(
                Game, Profile, Path.Combine(Root, "staging"), Path.Combine(Root, "packages"), SavingDefinition(),
                Recipe().Id, "p", State, source, VanillaCacheRoot: Cache, ProvisionPolicy: PlanExecutionContext.CacheOnlyProvision);
            return new PlanExecutor(Context);
        }

        public PlanExecutor Executor(IBaseGameSource source, string? policy, Action? acceptedPlan = null)
        {
            Context = new PlanExecutionContext(
                Game, Profile, Path.Combine(Root, "staging"), Path.Combine(Root, "packages"), AmongUs, Recipe().Id, "p",
                State, source, VanillaCacheRoot: Cache, ProvisionPolicy: policy);
            return new PlanExecutor(Context, acceptedPlan: acceptedPlan);
        }

        // The same recipe with a safe step in front of the provision: a refusal at the plan entry
        // must not run that step either.
        public OperationPlan MixedPlan() => OperationPlanner.Plan(MixedRecipe(), new PlannerContext("i", "p", Game, Profile,
            Path.Combine(Root, "staging"), Path.Combine(Root, "packages"), AmongUs,
            new PlanFacts(OperatingSystem.IsWindows() ? "windows" : "linux", "steam", Version,
                OperationCatalog.Capabilities, _ => false, Arch: "x86"), VanillaCacheRoot: Cache));

        // A plan with no provision at all: the preflight must leave it alone.
        public OperationPlan PlainPlan() => OperationPlanner.Plan(PlainRecipe(), new PlannerContext("i", "p", Game, Profile,
            Path.Combine(Root, "staging"), Path.Combine(Root, "packages"), AmongUs,
            new PlanFacts(OperatingSystem.IsWindows() ? "windows" : "linux", "steam", Version,
                OperationCatalog.Capabilities, _ => false, Arch: "x86"), VanillaCacheRoot: Cache));

        public string PlainDirectory => Path.Combine(Game, "BepInEx", "plugins");

        private static Recipe MixedRecipe() => RecipeParser.ParseYaml("""
            schemaVersion: omrl/v0alpha1
            id: test.provision-mixed
            version: 1.0.0
            metadata:
              title: { pl-PL: Fixture, en: Fixture }
            target:
              game: among-us
              systems: [windows, linux]
            requires:
              capabilities: [directory.ensure, game.provision]
            steps:
              - id: plugins
                use: directory.ensure
                with: { path: "game://BepInEx/plugins" }
              - id: provision
                use: game.provision
                with: { store: steam, version: "2026.8.18" }
            """);

        private static Recipe PlainRecipe() => RecipeParser.ParseYaml("""
            schemaVersion: omrl/v0alpha1
            id: test.no-provision
            version: 1.0.0
            metadata:
              title: { pl-PL: Fixture, en: Fixture }
            target:
              game: among-us
              systems: [windows, linux]
            requires:
              capabilities: [directory.ensure]
            steps:
              - id: plugins
                use: directory.ensure
                with: { path: "game://BepInEx/plugins" }
            """);

        private static Recipe Recipe() => RecipeParser.ParseYaml("""
            schemaVersion: omrl/v0alpha1
            id: test.provision-policy
            version: 1.0.0
            metadata:
              title: { pl-PL: Fixture, en: Fixture }
            target:
              game: among-us
              systems: [windows, linux]
            requires:
              capabilities: [game.provision]
            steps:
              - id: provision
                use: game.provision
                with: { store: steam, version: "2026.8.18" }
            """);

        public void Dispose()
        {
            if (Directory.Exists(Root)) Directory.Delete(Root, recursive: true);
        }
    }

    private static void WriteEntry(string entry, string seed)
    {
        Directory.CreateDirectory(entry);
        File.WriteAllText(Path.Combine(entry, "Among Us.exe"), seed);
        VanillaCache.WriteMarker(entry, new VanillaCacheMarker("steam", Version, null, "test", DateTimeOffset.UtcNow));
    }

    private static ExecutionJournal Run(PlanExecutor executor, OperationPlan plan) => new InstallOrchestrator(executor).Run(plan);

    [Fact]
    public void Cache_only_provision_copies_the_verified_vanilla_into_the_tree_without_fetching()
    {
        using var fixture = new Fixture();
        var source = new CountedSource();
        var entryBefore = Snapshot(fixture.Entry);

        var journal = Run(fixture.Executor(source, PlanExecutionContext.CacheOnlyProvision), fixture.Plan());

        Assert.Equal(JournalState.Completed, journal.State);
        Assert.Equal("vanilla", File.ReadAllText(Path.Combine(fixture.Game, "Among Us.exe")));
        Assert.Equal(0, source.Calls);
        Assert.Equal(entryBefore, Snapshot(fixture.Entry)); // the cache is only read
    }

    [Fact]
    public void Cache_only_provision_refuses_a_missing_entry_and_fetches_nothing()
    {
        using var fixture = new Fixture();
        Directory.Delete(fixture.Entry, recursive: true);
        var source = new CountedSource();

        var error = Assert.Throws<PhaketException>(() => Run(fixture.Executor(source, PlanExecutionContext.CacheOnlyProvision), fixture.Plan()));

        Assert.Equal(ErrorCodes.ArtifactMissing, error.Error.Code);
        Assert.Equal(0, source.Calls);
        Assert.False(File.Exists(Path.Combine(fixture.Game, "Among Us.exe")));
        Assert.False(Directory.Exists(fixture.Entry));
    }

    [Fact]
    public void Default_policy_fetches_a_missing_entry_publishes_it_and_copies_it()
    {
        using var fixture = new Fixture();
        Directory.Delete(fixture.Entry, recursive: true);
        var source = new CountedSource();

        var journal = Run(fixture.Executor(source, null), fixture.Plan());

        Assert.Equal(JournalState.Completed, journal.State);
        Assert.Equal(1, source.Calls);
        Assert.Equal("fetched", File.ReadAllText(Path.Combine(fixture.Entry, "Among Us.exe")));
        Assert.NotNull(VanillaCache.ReadMarker(fixture.Entry));
        Assert.Equal("fetched", File.ReadAllText(Path.Combine(fixture.Game, "Among Us.exe")));
        Assert.Empty(Directory.GetFileSystemEntries(fixture.Cache, "*staging*", SearchOption.AllDirectories));
    }

    // The publication never replaces an entry that appeared while the fetch ran.
    [Fact]
    public void A_fetch_never_replaces_an_entry_that_appeared_meanwhile()
    {
        using var fixture = new Fixture();
        Directory.Delete(fixture.Entry, recursive: true);
        var source = new AppearingSource(fixture.Entry);

        var error = Assert.Throws<PhaketException>(() => Run(fixture.Executor(source, null), fixture.Plan()));

        Assert.Equal(ErrorCodes.ValidationFailed, error.Error.Code);
        Assert.Equal("someone else's", File.ReadAllText(Path.Combine(fixture.Entry, "keep.txt")));
        Assert.False(File.Exists(Path.Combine(fixture.Game, "Among Us.exe")));
    }

    private sealed class AppearingSource(string entry) : IBaseGameSource
    {
        public Task<BaseGamePrepareResult> TryPrepareAsync(string store, string version, string? manifestId,
            string targetDirectory, CancellationToken ct = default, string? depotId = null)
        {
            Directory.CreateDirectory(targetDirectory);
            File.WriteAllText(Path.Combine(targetDirectory, "Among Us.exe"), "fetched");
            Directory.CreateDirectory(entry);
            File.WriteAllText(Path.Combine(entry, "keep.txt"), "someone else's");
            return Task.FromResult(BaseGamePrepareResult.Ok);
        }
    }

    [Fact]
    public void A_cache_entry_holding_a_link_is_refused_and_left_as_it_is()
    {
        using var fixture = new Fixture();
        var outside = Directory.CreateDirectory(Path.Combine(fixture.Root, "outside")).FullName;
        File.WriteAllText(Path.Combine(outside, "victim.txt"), "OUTSIDE-SECRET");
        if (!Pak146SymlinkTreeTests.TryFileLink(Path.Combine(fixture.Entry, "linked.bin"), Path.Combine(outside, "victim.txt")))
            return;
        VanillaCache.WriteMarker(fixture.Entry, new VanillaCacheMarker("steam", Version, null, "test", DateTimeOffset.UtcNow));
        var source = new CountedSource();
        var entryBefore = Snapshot(fixture.Entry);

        Assert.Throws<PhaketException>(() => Run(fixture.Executor(source, PlanExecutionContext.CacheOnlyProvision), fixture.Plan()));

        Assert.Equal(0, source.Calls);
        Assert.Equal(entryBefore, Snapshot(fixture.Entry));
        Assert.Equal("OUTSIDE-SECRET", File.ReadAllText(Path.Combine(outside, "victim.txt")));
        Assert.False(File.Exists(Path.Combine(fixture.Game, "Among Us.exe")));
    }

    [Fact]
    public void A_cache_entry_that_lost_its_hash_is_not_trusted()
    {
        using var fixture = new Fixture();
        File.Delete(Path.Combine(fixture.Entry, VanillaCache.HashFileName));
        var source = new CountedSource();

        Assert.Throws<PhaketException>(() => Run(fixture.Executor(source, PlanExecutionContext.CacheOnlyProvision), fixture.Plan()));

        Assert.Equal(0, source.Calls);
        Assert.False(File.Exists(Path.Combine(fixture.Game, "Among Us.exe")));
    }

    [Fact]
    public void Unknown_policy_is_refused_at_construction()
    {
        using var fixture = new Fixture();
        var error = Assert.Throws<PhaketException>(() => fixture.Executor(new CountedSource(), "cache_only"));
        Assert.Equal(ErrorCodes.ValidationFailed, error.Error.Code);
    }

    [Fact]
    public void Plan_without_a_provision_still_runs()
    {
        using var fixture = new Fixture();
        var plan = fixture.PlainPlan();
        Assert.DoesNotContain(plan.Operations, o => o.Kind == "game.provision");

        var journal = Run(fixture.Executor(new CountedSource(), null), plan);

        Assert.Equal(JournalState.Completed, journal.State);
        Assert.True(Directory.Exists(fixture.PlainDirectory));
    }

    private static Dictionary<string, string> Snapshot(string root) => Directory.Exists(root)
        ? Directory.GetFiles(root, "*", SearchOption.AllDirectories)
            .ToDictionary(file => Path.GetRelativePath(root, file).Replace('\\', '/'),
                file => Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(File.ReadAllBytes(file))))
        : new Dictionary<string, string>();
}