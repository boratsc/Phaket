using Phaket.Core.Domain;
using Phaket.Core.Execution;
using Phaket.Core.Execution.SaveBackup;
using Phaket.Core.Mods;
using Phaket.Core.Omrl;

namespace Phaket.Core.Tests;

// PAK-146 review: game.provision is fail-closed. Plan-entry tests check that refusal happens
// before backup, journal and game-tree writes; the appended-operation test checks that an earlier
// safe operation can run before the provision is refused. Fixtures only: temp trees, no game,
// no Steam, no network.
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

    // Approve is the plan-entry guard: a provision plan is refused before a journal is written.
    private static PhaketException Refused(PlanExecutor executor, OperationPlan plan) =>
        Assert.Throws<PhaketException>(() => executor.Approve(plan));

    // The plan was made while the entry existed; it vanished before Approve ran.
    [Fact]
    public void Approve_refuses_a_provision_whose_entry_vanished_after_planning()
    {
        using var fixture = new Fixture();
        var plan = fixture.Plan();
        var source = new CountedSource();
        var executor = fixture.Executor(source, PlanExecutionContext.CacheOnlyProvision);
        Directory.Delete(fixture.Entry, recursive: true);
        var before = Snapshot(fixture.Game);

        var error = Refused(executor, plan);

        // The plan-entry refusal leaves the source and game tree untouched.
        Assert.Equal(PackageMaterializer.DisabledCode, error.Error.Code);
        Assert.Equal(0, source.Calls);
        Assert.Equal(before, Snapshot(fixture.Game));
        Assert.False(Directory.Exists(fixture.Entry), "the refused plan does not recreate the entry");
        Assert.Empty(Directory.GetFileSystemEntries(fixture.Cache, "*.partial-*", SearchOption.AllDirectories));
        // Refusal creates neither a cache lock nor a journal file.
        Assert.Empty(Directory.GetFileSystemEntries(Path.Combine(fixture.Cache, "among-us", "steam", Version), ".lock"));
        Assert.False(File.Exists(Path.Combine(fixture.Profile, "journal.json")), "no journal for a refused plan");
    }

    // Changing the entry after planning does not bypass the plan-entry refusal.
    [Fact]
    public void Approve_refuses_a_provision_whose_entry_changed_after_planning()
    {
        using var fixture = new Fixture();
        var plan = fixture.Plan();
        var source = new CountedSource();
        var executor = fixture.Executor(source, PlanExecutionContext.CacheOnlyProvision);
        File.WriteAllText(Path.Combine(fixture.Entry, "Among Us.exe"), "swapped");
        var entryBefore = Snapshot(fixture.Entry);
        var gameBefore = Snapshot(fixture.Game);

        var error = Refused(executor, plan);

        // The entry and game tree stay unchanged, and the source is not called.
        Assert.Equal(PackageMaterializer.DisabledCode, error.Error.Code);
        Assert.Equal(0, source.Calls);
        Assert.Equal(entryBefore, Snapshot(fixture.Entry));
        Assert.Equal(gameBefore, Snapshot(fixture.Game));
    }

    // Deterministic race: the entry exists when the plan is made and is dropped by the executor's
    // accepted-plan hook before Approve checks the plan.
    [Fact]
    public void Provision_dropped_before_approve_is_refused()
    {
        using var fixture = new Fixture();
        var plan = fixture.Plan();
        var source = new CountedSource();
        var entryBefore = Snapshot(fixture.Entry);
        var gameBefore = Snapshot(fixture.Game);

        var executor = fixture.Executor(source, PlanExecutionContext.CacheOnlyProvision,
            acceptedPlan: () => Directory.Delete(fixture.Entry, recursive: true));

        var refusal = Refused(executor, plan);

        // The plan-entry refusal does not recreate the dropped entry or call the source.
        Assert.Equal(PackageMaterializer.DisabledCode, refusal.Error.Code);
        Assert.Equal(0, source.Calls);
        Assert.Equal(gameBefore, Snapshot(fixture.Game));
        Assert.False(Directory.Exists(fixture.Entry), "the refused plan does not recreate the entry");
        Assert.True(entryBefore.Count > 0); // the entry was a real, populated one before the drop
    }

    // A present, verified entry does not bypass the plan-entry refusal.
    [Fact]
    public void Cache_only_provision_with_a_verified_entry_is_still_refused_at_approve()
    {
        using var fixture = new Fixture();
        var plan = fixture.Plan();
        var source = new CountedSource();
        var executor = fixture.Executor(source, PlanExecutionContext.CacheOnlyProvision);
        var entryBefore = Snapshot(fixture.Entry);
        var gameBefore = Snapshot(fixture.Game);

        var error = Refused(executor, plan);

        Assert.Equal(PackageMaterializer.DisabledCode, error.Error.Code);
        Assert.Equal(0, source.Calls);
        Assert.Equal(entryBefore, Snapshot(fixture.Entry));
        Assert.Equal(gameBefore, Snapshot(fixture.Game));
    }

    // A cache entry containing a link does not bypass the plan-entry refusal.
    [Fact]
    public void Approve_refuses_a_provision_whose_cache_entry_contains_a_link()
    {
        using var fixture = new Fixture();
        var outside = Directory.CreateDirectory(Path.Combine(fixture.Root, "outside")).FullName;
        File.WriteAllText(Path.Combine(outside, "victim.txt"), "OUTSIDE-SECRET");
        if (!Pak146SymlinkTreeTests.TryFileLink(Path.Combine(fixture.Entry, "linked.bin"), Path.Combine(outside, "victim.txt")))
            return;
        // The entry is re-hashed with the link in it: no hash is recorded, so it is not trusted.
        VanillaCache.WriteMarker(fixture.Entry,
            new VanillaCacheMarker("steam", Version, null, "test", DateTimeOffset.UtcNow));
        var plan = fixture.Plan();
        var source = new CountedSource();
        var executor = fixture.Executor(source, PlanExecutionContext.CacheOnlyProvision);
        var entryBefore = Snapshot(fixture.Entry);
        var gameBefore = Snapshot(fixture.Game);

        var error = Refused(executor, plan);

        // The plan-entry refusal leaves the entry and outside target unchanged.
        Assert.Equal(PackageMaterializer.DisabledCode, error.Error.Code);
        Assert.Equal(0, source.Calls);
        Assert.Equal(entryBefore, Snapshot(fixture.Entry));
        Assert.Equal(gameBefore, Snapshot(fixture.Game));
        Assert.Equal("OUTSIDE-SECRET", File.ReadAllText(Path.Combine(outside, "victim.txt")));
        Assert.True(File.Exists(Path.Combine(fixture.Entry, "linked.bin")), "the link is left where it was");
    }

    // Removing the recorded tree hash after planning does not bypass the plan-entry refusal.
    [Fact]
    public void Approve_refuses_a_provision_whose_entry_lost_its_hash()
    {
        using var fixture = new Fixture();
        File.Delete(Path.Combine(fixture.Entry, VanillaCache.HashFileName));
        var plan = fixture.Plan();
        var source = new CountedSource();
        var executor = fixture.Executor(source, PlanExecutionContext.CacheOnlyProvision);
        var entryBefore = Snapshot(fixture.Entry);

        var error = Refused(executor, plan);

        // The entry stays unchanged, no game executable appears and the source is not called.
        Assert.Equal(PackageMaterializer.DisabledCode, error.Error.Code);
        Assert.Equal(0, source.Calls);
        Assert.Equal(entryBefore, Snapshot(fixture.Entry));
        Assert.False(File.Exists(Path.Combine(fixture.Game, "Among Us.exe")));
    }

    // The default policy does not bypass the disabled provision path.
    [Fact]
    public void Default_policy_refuses_a_missing_entry_at_approve()
    {
        using var fixture = new Fixture();
        var plan = fixture.Plan();
        var source = new CountedSource();
        var executor = fixture.Executor(source, null);
        Directory.Delete(fixture.Entry, recursive: true);
        var gameBefore = Snapshot(fixture.Game);

        var error = Refused(executor, plan);

        Assert.Equal(PackageMaterializer.DisabledCode, error.Error.Code);
        Assert.Equal(0, source.Calls);
        Assert.Equal(gameBefore, Snapshot(fixture.Game));
        Assert.False(Directory.Exists(fixture.Entry), "the refused plan does not recreate the entry");
        Assert.Empty(Directory.GetFileSystemEntries(fixture.Cache, "*.partial-*", SearchOption.AllDirectories));
        Assert.False(File.Exists(Path.Combine(fixture.Profile, "journal.json")), "no journal for a refused plan");
    }

    // An unknown policy must not silently fall back to the default.
    [Fact]
    public void Unknown_policy_is_refused_at_construction()
    {
        using var fixture = new Fixture();
        var error = Assert.Throws<PhaketException>(() => fixture.Executor(new CountedSource(), "cache_only"));
        Assert.Equal(ErrorCodes.ValidationFailed, error.Error.Code);
    }

    // The lifecycle entry refuses before backup work: no backup folder or journal is created,
    // the source is not called, and the existing save and game files stay unchanged.
    [Fact]
    public void Lifecycle_entry_refuses_the_whole_plan_before_the_save_backup()
    {
        using var fixture = new Fixture();
        var saves = Path.Combine(fixture.Profile, "steam", "945360");
        Directory.CreateDirectory(saves);
        File.WriteAllText(Path.Combine(saves, "playerData"), "saved");
        var source = new CountedSource();
        var executor = fixture.SavingExecutor(source);
        var plan = fixture.SavingPlan();
        var gameBefore = Snapshot(fixture.Game);

        var error = Assert.Throws<PhaketException>(() => ((IPlanLifecycle)executor).Begin(plan));

        Assert.Equal(PackageMaterializer.DisabledCode, error.Error.Code);
        Assert.Equal(0, source.Calls);
        Assert.False(Directory.Exists(PlanLifecycle.SaveBackupRoot(fixture.Context!)), "no backup for a refused plan");
        Assert.False(File.Exists(Path.Combine(fixture.Profile, "journal.json")), "no journal for a refused plan");
        Assert.Equal(gameBefore, Snapshot(fixture.Game));
        Assert.Equal("saved", File.ReadAllText(Path.Combine(saves, "playerData")));
    }

    // The orchestrator's own entry: same refusal, so the save backup and the journal after it (and
    // the receipt it would send for a failed run) never happen.
    [Fact]
    public void Orchestrator_refuses_the_whole_plan_before_the_save_backup()
    {
        using var fixture = new Fixture();
        var saves = Path.Combine(fixture.Profile, "steam", "945360");
        Directory.CreateDirectory(saves);
        File.WriteAllText(Path.Combine(saves, "playerData"), "saved");
        var source = new CountedSource();
        var executor = fixture.SavingExecutor(source);
        var plan = fixture.SavingPlan();
        var receipts = new RecordingReceipts();
        var orchestrator = new InstallOrchestrator(executor, new ReceiptSender(receipts));
        var gameBefore = Snapshot(fixture.Game);

        var error = Assert.Throws<PhaketException>(() => orchestrator.Run(plan, receiptContext: new ReceiptContext("among-us", "steam", "Fixture")));

        Assert.Equal(PackageMaterializer.DisabledCode, error.Error.Code);
        Assert.Equal(0, source.Calls);
        Assert.False(Directory.Exists(PlanLifecycle.SaveBackupRoot(fixture.Context!)), "no backup for a refused plan");
        Assert.False(File.Exists(Path.Combine(fixture.Profile, "journal.json")), "no journal for a refused plan");
        Assert.Empty(receipts.Items);
        Assert.Equal(gameBefore, Snapshot(fixture.Game));
    }

    // A step in front of the provision would run first if only the per-operation check existed.
    // The plan entry refuses both operations, and no journal is written.
    [Fact]
    public void Orchestrator_runs_no_earlier_operation_of_a_plan_carrying_a_provision()
    {
        using var fixture = new Fixture();
        var plan = fixture.MixedPlan();
        Assert.Contains(plan.Operations, o => o.Kind == "directory.ensure");
        Assert.Contains(plan.Operations, o => o.Kind == "game.provision");
        var source = new CountedSource();
        var executor = fixture.Executor(source, PlanExecutionContext.CacheOnlyProvision);

        var error = Assert.Throws<PhaketException>(() => new InstallOrchestrator(executor).Run(plan));

        Assert.Equal(PackageMaterializer.DisabledCode, error.Error.Code);
        Assert.Equal(0, source.Calls);
        Assert.False(Directory.Exists(fixture.PlainDirectory), "the safe step before the provision did not run");
        Assert.False(File.Exists(Path.Combine(fixture.Profile, "journal.json")));
    }

    // Execute is the other entry a host can drive: it refuses before the save backup and does
    // not persist or change the caller's Approved journal.
    [Fact]
    public void Execute_refuses_the_whole_plan_before_the_save_backup()
    {
        using var fixture = new Fixture();
        var saves = Path.Combine(fixture.Profile, "steam", "945360");
        Directory.CreateDirectory(saves);
        File.WriteAllText(Path.Combine(saves, "playerData"), "saved");
        var source = new CountedSource();
        var executor = fixture.SavingExecutor(source);
        Assert.Equal(["profile://steam/945360"], fixture.Context!.Game.SavePaths);
        var plan = fixture.SavingPlan();
        var journal = new ExecutionJournal(
            ExecutionJournal.CurrentSchemaVersion, "pak146-execute", plan.PlanId, JournalState.Approved, []);
        var gameBefore = Snapshot(fixture.Game);

        var error = Assert.Throws<PhaketException>(() => executor.Execute(plan, journal));

        Assert.Equal(PackageMaterializer.DisabledCode, error.Error.Code);
        Assert.Equal(0, source.Calls);
        Assert.False(Directory.Exists(PlanLifecycle.SaveBackupRoot(fixture.Context!)), "no backup for a refused plan");
        Assert.Equal(JournalState.Approved, journal.State);
        Assert.Empty(journal.Entries);
        Assert.Null(PlanExecutor.LoadJournal(fixture.Profile));
        Assert.Equal(gameBefore, Snapshot(fixture.Game));
        Assert.Equal("saved", File.ReadAllText(Path.Combine(saves, "playerData")));
    }

    // The preflight is limited to plans that carry the operation: a plain plan still approves,
    // runs and completes.
    [Fact]
    public void Plan_without_a_provision_still_runs()
    {
        using var fixture = new Fixture();
        var plan = fixture.PlainPlan();
        Assert.DoesNotContain(plan.Operations, o => o.Kind == "game.provision");
        var executor = fixture.Executor(new CountedSource(), null);

        var journal = new InstallOrchestrator(executor).Run(plan);

        Assert.Equal(JournalState.Completed, journal.State);
        Assert.True(Directory.Exists(fixture.PlainDirectory));
    }

    // PAK-146 review: Approve writes the journal, so it is a side effect of its own — over an
    // earlier transaction's journal at the same profile path. A plan the preflight refuses must
    // not reach it: the Completed journal of a finished install, its single entry and a canary
    // file beside it stay byte-identical (and no `path` is even reported).
    [Fact]
    public void Approve_of_a_plan_carrying_a_provision_leaves_an_earlier_completed_journal_untouched()
    {
        using var fixture = new Fixture();
        var plain = fixture.PlainPlan();
        var first = fixture.Executor(new CountedSource(), null);
        var completed = new InstallOrchestrator(first).Run(plain);
        Assert.Equal(JournalState.Completed, completed.State);
        var canary = Path.Combine(fixture.Game, "user", "settings.txt");
        Directory.CreateDirectory(Path.GetDirectoryName(canary)!);
        File.WriteAllText(canary, "user-owned");
        var journalBefore = File.ReadAllText(Path.Combine(fixture.Profile, "journal.json"));
        var canaryBefore = Snapshot(Path.Combine(fixture.Game, "user"));
        var gameBefore = Snapshot(fixture.Game);
        var second = fixture.Executor(new CountedSource(), null);

        var error = Assert.Throws<PhaketException>(() => second.Approve(fixture.Plan()));

        Assert.Equal(PackageMaterializer.DisabledCode, error.Error.Code);
        Assert.Equal(journalBefore, File.ReadAllText(Path.Combine(fixture.Profile, "journal.json")));
        var persisted = Assert.IsType<ExecutionJournal>(PlanExecutor.LoadJournal(fixture.Profile));
        Assert.Equal(JournalState.Completed, persisted.State);
        Assert.Single(persisted.Entries);
        Assert.Equal(canaryBefore, Snapshot(Path.Combine(fixture.Game, "user")));
        Assert.Equal(gameBefore, Snapshot(fixture.Game));
        Assert.Equal("user-owned", File.ReadAllText(canary));
    }

    // Approve of a mixed plan is refused with the same code and no journal appears at all: the
    // safe step in front of the provision is never reached, and nothing was written to check.
    [Fact]
    public void Approve_of_a_plan_with_an_earlier_operation_writes_no_journal()
    {
        using var fixture = new Fixture();
        var plan = fixture.MixedPlan();
        var executor = fixture.Executor(new CountedSource(), null);

        var error = Assert.Throws<PhaketException>(() => executor.Approve(plan));

        Assert.Equal(PackageMaterializer.DisabledCode, error.Error.Code);
        Assert.False(File.Exists(Path.Combine(fixture.Profile, "journal.json")));
        Assert.False(Directory.Exists(fixture.PlainDirectory));
        Assert.Empty(Snapshot(fixture.Game));
    }

    // The attempt a host runs is several plans. The attempt-wide check refuses the WHOLE list
    // before the first one is approved or run: a plan 1 of 2 that writes must not be completed
    // (and later uninstalled) for plan 2's refusal.
    [Fact]
    public void Attempt_wide_check_refuses_every_plan_before_the_first_runs()
    {
        using var fixture = new Fixture();
        OperationPlan[] attempt = [fixture.PlainPlan(), fixture.Plan()];
        var executor = fixture.Executor(new CountedSource(), null);

        var error = Assert.Throws<PhaketException>(() => PlanExecutor.RefuseProvision(attempt));

        Assert.Equal(PackageMaterializer.DisabledCode, error.Error.Code);
        Assert.False(Directory.Exists(fixture.PlainDirectory), "plan 1 never wrote");
        Assert.False(File.Exists(Path.Combine(fixture.Profile, "journal.json")));
    }

    // The attempt-wide check only rejects plans in the supplied list. A plain plan passes it;
    // a separate provision plan presented afterwards is still refused at its plan entry.
    [Fact]
    public void Attempt_wide_check_allows_a_plain_plan_but_a_later_provision_plan_is_refused()
    {
        using var fixture = new Fixture();
        var plain = fixture.PlainPlan();
        OperationPlan[] attempt = [plain];
        var executor = fixture.Executor(new CountedSource(), null);

        PlanExecutor.RefuseProvision(attempt); // the plain plan is not refused

        Assert.Equal(PackageMaterializer.DisabledCode,
            Refused(executor, fixture.Plan()).Error.Code);
        Assert.False(File.Exists(Path.Combine(fixture.Profile, "journal.json")), "no journal for the refused plan");
        Assert.False(Directory.Exists(fixture.PlainDirectory));
    }

    // A provision appended after the attempt check and Approve is caught by ExecuteOperation.
    // The safe first operation runs with a real Approved journal and moves it to Executing;
    // the provision is then refused without being journaled.
    [Fact]
    public void A_provision_appended_after_approval_is_refused_at_its_operation()
    {
        using var fixture = new Fixture();
        var plain = fixture.PlainPlan();
        OperationPlan[] attempt = [plain];
        PlanExecutor.RefuseProvision(attempt);
        var source = new CountedSource();
        var executor = fixture.Executor(source, null);

        var journal = executor.Approve(plain);
        journal = executor.ExecuteOperation(plain, journal, plain.Operations[0].OpId);
        Assert.Equal(JournalState.Executing, journal.State);

        var provision = fixture.Plan().Operations[0];
        var appended = plain with { Operations = [.. plain.Operations, provision] };
        var error = Assert.Throws<PhaketException>(() => executor.ExecuteOperation(appended, journal, provision.OpId));

        Assert.Equal(PackageMaterializer.DisabledCode, error.Error.Code);
        Assert.Equal(0, source.Calls);
        Assert.True(Directory.Exists(fixture.PlainDirectory), "the operation before the provision ran");
        var persisted = Assert.IsType<ExecutionJournal>(PlanExecutor.LoadJournal(fixture.Profile));
        Assert.Equal(JournalState.Executing, persisted.State);
        Assert.Contains(persisted.Entries, entry =>
            entry.Intent.OpId == plain.Operations[0].OpId && entry.Applied && entry.Verified);
        Assert.DoesNotContain(persisted.Entries, entry => entry.Intent.Kind == "game.provision");
    }

    private sealed class RecordingReceipts : IReceiptTransport
    {
        public List<ModReceipt> Items { get; } = [];

        public Task PostAsync(string path, ModReceipt receipt, CancellationToken cancellationToken)
        {
            Items.Add(receipt);
            return Task.CompletedTask;
        }
    }

    private static Dictionary<string, string> Snapshot(string root) => Directory.Exists(root)
        ? Directory.GetFiles(root, "*", SearchOption.AllDirectories)
            .ToDictionary(file => Path.GetRelativePath(root, file).Replace('\\', '/'),
                file => Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(File.ReadAllBytes(file))))
        : new Dictionary<string, string>();
}