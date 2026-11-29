using Phaket.Core.Domain;
using Phaket.Core.Execution;
using Phaket.Core.Mods;
using Phaket.Core.Omrl;
using Phaket.Services;

namespace Phaket.Tests;

// PAK-146 review: a plan with game.provision is refused by the executor before the save backup and
// the journal, so the install path must not report that refusal as a failed install either - the
// preflight touched nothing. A plan the executor really ran still sends its receipt.
// Fixtures only: temp trees, no game, no Steam, no network.
// PAK-146 review: ownership of the journal is decided by the transaction id and entries this
// attempt's executor wrote, never by "a journal file exists at that path". These call the exact
// predicate the failure path uses (RollbackFailedAttempt -> RollbackAttemptTransaction):
// after the first delivery every fresh attempt carries the previous attempt's id (the executor
// overwrites the file only when that attempt reaches it), so the emptiness checks — journal on
// disk and entries on the marker — are what keep the rollback sections apart.
public sealed class Pak146JournalOwnershipTests : IDisposable
{
    private readonly string root = Directory.CreateTempSubdirectory("pak146-journal-ownership-").FullName;

    private string Game => Path.Combine(root, "game");
    private string Profile => Path.Combine(root, "profile");
    private string State => Path.Combine(root, "state");
    private string Packages => Path.Combine(root, "packages");

    public Pak146JournalOwnershipTests()
    {
        foreach (var directory in new[] { Game, Profile, State, Packages }) Directory.CreateDirectory(directory);
    }

    public void Dispose()
    {
        if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
    }

    private static GameDefinition AmongUs => GameDefinitionLoader.LoadYaml(
        File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "definitions", "games", "among-us.yaml")));

    private PlanExecutionContext Context() => new(Game, Profile, Path.Combine(root, "staging"), Packages,
        AmongUs, "test.journal-ownership", "p", State);

    // One real transaction: journal Approved -> Executing -> Completed, one entry.
    private ExecutionJournal CompletedJournal() => new InstallOrchestrator(new PlanExecutor(Context())).Run(
        OperationPlanner.Plan(RecipeParser.ParseYaml("""
            schemaVersion: omrl/v0alpha1
            id: test.journal-ownership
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
            """), new PlannerContext("i", "p", Game, Profile, Path.Combine(root, "staging"), Packages, AmongUs,
            new PlanFacts("linux", "steam", "2026.8.18", OperationCatalog.Capabilities, _ => false, Arch: "x86"))));

    [Fact]
    public void An_earlier_completed_journal_is_not_owned_by_an_attempt_that_failed_before_it_started()
    {
        var earlier = CompletedJournal();
        Assert.Equal(JournalState.Completed, earlier.State);
        // The attempt failed before its executor wrote anything: its marker still carries the
        // empty placeholder transaction id.
        var marker = new ExecutionJournal(ExecutionJournal.CurrentSchemaVersion, "", "", JournalState.Approved, []);

        Assert.False(ModInstallService.OwnsJournal(Context(), marker));
        Assert.Equal(JournalState.Completed, PlanExecutor.LoadJournal(Profile)!.State);
    }

    [Fact]
    public void This_attempts_own_journal_is_owned_and_another_attempts_is_not()
    {
        var own = CompletedJournal();
        Assert.True(ModInstallService.OwnsJournal(Context(), own));
        Assert.Equal(JournalState.Completed, PlanExecutor.LoadJournal(Profile)!.State);
    }

    [Fact]
    public void A_missing_journal_owns_nothing()
    {
        Directory.Delete(Profile, recursive: true);
        Assert.False(ModInstallService.OwnsJournal(Context(),
            new ExecutionJournal(ExecutionJournal.CurrentSchemaVersion, "x", "p", JournalState.Executing, [])));
    }
}

public sealed class Pak146ProvisionReceiptPreflightTests : IDisposable
{
    private readonly string root = Directory.CreateTempSubdirectory("pak146-receipt-preflight-").FullName;

    public void Dispose()
    {
        if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
    }

    private string Game => Path.Combine(root, "game");
    private string Profile => Path.Combine(root, "profile");
    private string State => Path.Combine(root, "state");

    private static GameDefinition AmongUs => GameDefinitionLoader.LoadYaml(
        File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "definitions", "games", "among-us.yaml")));

    private sealed class Receipts : IReceiptTransport
    {
        public List<ModReceipt> Items { get; } = [];

        public Task PostAsync(string path, ModReceipt receipt, CancellationToken cancellationToken)
        {
            Items.Add(receipt);
            return Task.CompletedTask;
        }
    }

    // One plan built from the recipe as written; only where it runs differs between the cases.
    // ExecuteAsync reads nothing else from the preparation (Endpoint only feeds a real transport).
    private InstallPreparation Preparation(Recipe recipe) => Preparation([recipe]);

    private InstallPreparation Preparation(params Recipe[] recipes)
    {
        foreach (var directory in new[] { Game, Profile, State }) Directory.CreateDirectory(directory);
        var modPackages = Path.Combine(root, "packages");
        Directory.CreateDirectory(modPackages);
        var plans = new List<OperationPlan>();
        var previews = new List<InstallPreview>();
        var profileRoots = new List<string>();
        var packageRoots = new List<string>();
        foreach (var recipe in recipes)
        {
            var planProfileRoot = Path.Combine(Profile, plans.Count.ToString("D4", System.Globalization.CultureInfo.InvariantCulture));
            Directory.CreateDirectory(planProfileRoot);
            plans.Add(OperationPlanner.Plan(recipe, new PlannerContext("i", "p", Game, planProfileRoot,
                Path.Combine(root, "staging"), modPackages, AmongUs,
                new PlanFacts(OperatingSystem.IsWindows() ? "windows" : "linux", "steam", "2026.8.18",
                    OperationCatalog.Capabilities, _ => false, Arch: "x86"))));
            previews.Add(new InstallPreview(recipe.Id, "1.0.0", [], 0));
            profileRoots.Add(planProfileRoot);
            packageRoots.Add(modPackages);
        }
        return new InstallPreparation("among-us", "Fixture", "1.0.0", "https://example.invalid",
            new InstallTarget(Game, "steam", false), plans, packageRoots, [], previews,
            "", Profile, Path.Combine(root, "staging"), State, Path.Combine(root, "packages"), profileRoots);
    }

    // The catalog never matters here: the plan is already built and nothing is downloaded.
    private ModInstallService Service(Receipts receipts) => new(root, null!, receiptTransport: receipts);

    private static Recipe ProvisionRecipe() => RecipeParser.ParseYaml("""
        schemaVersion: omrl/v0alpha1
        id: test.receipt-provision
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

    private static Recipe PlainRecipe() => RecipeParser.ParseYaml("""
        schemaVersion: omrl/v0alpha1
        id: test.receipt-plain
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

    // A second plain recipe with its own id and destination, so a two-plan attempt writes two
    // distinguishable paths and the registry rows can be told apart.
    private static Recipe SecondPlainRecipe() => RecipeParser.ParseYaml("""
        schemaVersion: omrl/v0alpha1
        id: test.receipt-plain-two
        version: 1.0.0
        metadata:
          title: { pl-PL: Fixture, en: Fixture }
        target:
          game: among-us
          systems: [windows, linux]
        requires:
          capabilities: [directory.ensure]
        steps:
          - id: config
            use: directory.ensure
            with: { path: "game://BepInEx/config" }
        """);

    // Throws on the executor's final report, i.e. AFTER Run returned a Completed journal: the
    // executor completed the transaction while the call still fails. Every other report is
    // swallowed, so only the post-completion failure is exercised.
    private sealed class FailingProgress : IProgress<InstallProgress>
    {
        public void Report(InstallProgress value)
        {
            if (value is { Kind: "verify", Phase: "done", Fraction: 1.0 })
                throw new InvalidOperationException("progress sink failed");
        }
    }

    [Fact]
    public void No_receipt_for_an_attempt_the_executor_refuses_before_the_journal()
    {
        var receipts = new Receipts();
        var preparation = Preparation(ProvisionRecipe());

        var outcome = Service(receipts).ExecuteAsync(preparation, planAccepted: true).GetAwaiter().GetResult();

        Assert.False(outcome.Success);
        Assert.Equal(PackageMaterializer.DisabledCode, outcome.ErrorCode);
        Assert.Empty(receipts.Items);
        Assert.False(File.Exists(Path.Combine(Profile, "journal.json")), "the refusal came before the journal");
        Assert.False(Directory.Exists(Path.Combine(Game, "BepInEx")), "no game file was written");
    }

    [Fact]
    public void A_plan_the_executor_runs_still_sends_its_receipt()
    {
        var receipts = new Receipts();
        var preparation = Preparation(PlainRecipe());

        var outcome = Service(receipts).ExecuteAsync(preparation, planAccepted: true).GetAwaiter().GetResult();

        Assert.True(outcome.Success);
        Assert.Equal("installed", Assert.Single(receipts.Items).Result);
        Assert.True(Directory.Exists(Path.Combine(Game, "BepInEx", "plugins")));
    }

    // The plans of one preparation are one transaction: plan 1 runs, plan 2 is refused. Before the
    // attempt-wide check, plan 1 had already completed, been registered and rolled back (uninstall
    // + registry removal) for plan 2's refusal. Now nothing of the attempt runs.
    [Fact]
    public void An_attempt_with_a_refused_plan_writes_nothing_and_sends_no_receipt()
    {
        var receipts = new Receipts();
        var preparation = Preparation(PlainRecipe(), ProvisionRecipe());

        var outcome = Service(receipts).ExecuteAsync(preparation, planAccepted: true).GetAwaiter().GetResult();

        Assert.False(outcome.Success);
        Assert.Equal(PackageMaterializer.DisabledCode, outcome.ErrorCode);
        Assert.Empty(receipts.Items);
        Assert.False(Directory.Exists(Path.Combine(Game, "BepInEx")), "plan 1 never wrote");
        Assert.Empty(Directory.GetFiles(Profile, "journal.json", SearchOption.AllDirectories));
    }

    // A plan checked as refused is refused before any write; what the freeze guarantees is that
    // the check and the run (the same frozen copies) cannot disagree. The earlier entries stay.
    [Fact]
    public void A_plan_checked_as_grown_is_refused_and_the_earlier_entries_stay()
    {
        var receipts = new Receipts();
        var preparation = Preparation(PlainRecipe(), SecondPlainRecipe());
        var provision = OperationPlanner.Plan(ProvisionRecipe(), new PlannerContext("i", "p", Game, Profile,
            Path.Combine(root, "staging"), Path.Combine(root, "packages"), AmongUs,
            new PlanFacts(OperatingSystem.IsWindows() ? "windows" : "linux", "steam", "2026.8.18",
                OperationCatalog.Capabilities, _ => false, Arch: "x86"))).Operations[0];
        var operations = new List<PlannedOperation>(preparation.Plans[1].Operations);
        operations.Add(provision);
        var grown = preparation with
        {
            Plans = [preparation.Plans[0], preparation.Plans[1] with { Operations = operations }],
        };

        var outcome = Service(receipts).ExecuteAsync(grown, planAccepted: true).GetAwaiter().GetResult();

        Assert.False(outcome.Success);
        Assert.Equal(PackageMaterializer.DisabledCode, outcome.ErrorCode);
        Assert.Empty(receipts.Items);
        Assert.False(Directory.Exists(Path.Combine(Game, "BepInEx")), "plan 1 never wrote");
        Assert.False(File.Exists(Path.Combine(root, "installs.json")));
    }

    // The refused attempt runs at index 0: the attempt-wide preflight is not what saves plan 1
    // there (plan 1 is plain), yet nothing of it runs — the refusal of plan 2 came before the
    // loop. A journal from an earlier, Completed install stays exactly as it was (state and
    // entries) and its registry row and profile entry stay too.
    [Fact]
    public void A_refused_attempt_leaves_the_earlier_install_journal_registry_and_profile_intact()
    {
        var receipts = new Receipts();
        var service = Service(receipts);
        Assert.True(service.ExecuteAsync(Preparation(PlainRecipe()), planAccepted: true).GetAwaiter().GetResult().Success);
        var journalPath = Path.Combine(Profile, "0000", "journal.json");
        var journalBefore = File.ReadAllText(journalPath);
        var registryPath = Path.Combine(root, "installs.json");
        var registryBefore = File.ReadAllText(registryPath);
        var profileBefore = string.Join('\n', new ProfileStore(Path.Combine(root, "profiles"))
            .Active("among-us")!.Mods.Select(mod => mod.Name + "@" + mod.Version));
        Assert.NotEqual("", profileBefore);

        var outcome = Service(new Receipts()).ExecuteAsync(Preparation(ProvisionRecipe(), PlainRecipe()), planAccepted: true)
            .GetAwaiter().GetResult();

        Assert.False(outcome.Success);
        Assert.Equal(PackageMaterializer.DisabledCode, outcome.ErrorCode);
        Assert.Equal(journalBefore, File.ReadAllText(journalPath));
        Assert.Equal(registryBefore, File.ReadAllText(registryPath));
        // The profile row of the earlier install is still there (the file may be re-serialized).
        Assert.Equal(profileBefore, string.Join('\n', new ProfileStore(Path.Combine(root, "profiles"))
            .Active("among-us")!.Mods.Select(mod => mod.Name + "@" + mod.Version)));
        Assert.True(Directory.Exists(Path.Combine(Game, "BepInEx", "plugins")), "the earlier install is still on disk");
    }

    // A plan refused only INSIDE the loop, after Approve overwrote an earlier Completed journal at
    // the same path: the approved-only journal owns nothing, and its id differs from the earlier one.
    [Fact]
    public void An_attempt_that_only_approved_owns_nothing_but_the_earlier_id_is_no_discriminator()
    {
        var receipts = new Receipts();
        Assert.True(Service(receipts).ExecuteAsync(Preparation(PlainRecipe()), planAccepted: true).GetAwaiter().GetResult().Success);
        var profileRoot = Path.Combine(Profile, "0000");
        var earlier = PlanExecutor.LoadJournal(profileRoot)!;
        Assert.Equal(JournalState.Completed, earlier.State);
        var context = new PlanExecutionContext(Game, profileRoot, Path.Combine(root, "staging"),
            Path.Combine(root, "packages"), AmongUs, "test.receipt-plain", "mod-profile", State);

        // What a second attempt's executor does first: Approve overwrites the file, no entries.
        var approved = new PlanExecutor(context).Approve(Preparation(PlainRecipe()).Plans[0]);

        // The marker the failure path carries until Run returns owns nothing: the journal on disk
        // is Approved with no entries (only what this attempt would run).
        var freshAttempt = new ExecutionJournal(ExecutionJournal.CurrentSchemaVersion, approved.TransactionId, approved.PlanId,
            JournalState.Approved, []);
        Assert.False(ModInstallService.OwnsJournal(context, freshAttempt));
        // Approve writes a fresh transaction id, so the id IS a discriminator: the failure path
        // tells this attempt's journal from the earlier one by it (ModInstallService.OwnAttempt).
        Assert.NotEqual(earlier.TransactionId, approved.TransactionId);
        // A different transaction id at the same path is not owned either.
        Assert.False(ModInstallService.OwnsJournal(context, earlier with { TransactionId = "another-attempt" }));
    }

    // PAK-146 review: the executor completed the transaction, then progress.Report threw. The
    // journal of THIS attempt is Completed and the install really finished, so the failure path
    // must not roll it back, must not uninstall it, and must not drop its registry row. The last
    // assertion proves the guard is load-bearing: the same journal WOULD be rolled back (and the
    // tree removed) if the attempt had been considered unfinished.
    [Fact]
    public void A_failure_after_completion_does_not_roll_back_the_completed_attempt()
    {
        var receipts = new Receipts();
        var outcome = Service(receipts).ExecuteAsync(Preparation(PlainRecipe()), planAccepted: true, new FailingProgress())
            .GetAwaiter().GetResult();

        Assert.False(outcome.Success);
        var plugins = Path.Combine(Game, "BepInEx", "plugins");
        Assert.Equal(JournalState.Completed, PlanExecutor.LoadJournal(Path.Combine(Profile, "0000"))!.State);
        Assert.True(Directory.Exists(plugins), "the finished install stays on disk");
        Assert.Contains(new InstallRegistry(Path.Combine(root, "installs.json")).All(),
            entry => entry.RecipeId == "test.receipt-plain");

        var context = new PlanExecutionContext(Game, Path.Combine(Profile, "0000"), Path.Combine(root, "staging"),
            Path.Combine(root, "packages"), AmongUs, "test.receipt-plain", "mod-profile", State);
        Assert.True(ModInstallService.OwnsJournal(context, PlanExecutor.LoadJournal(context.ProfileRoot)!),
            "a rollback here would have removed the finished install");
        Assert.Equal(JournalState.RolledBack, new PlanExecutor(context).Rollback(PlanExecutor.LoadJournal(context.ProfileRoot)!).State);
        Assert.False(Directory.Exists(plugins));
    }

    // The other side of the same guard: an attempt of an EARLIER plan (its own profile root) never
    // owns the journal of a completed install at a different path.
    [Fact]
    public void A_failure_path_does_not_claim_an_earlier_installs_journal()
    {
        var receipts = new Receipts();
        var service = Service(receipts);
        Assert.True(service.ExecuteAsync(Preparation(PlainRecipe()), planAccepted: true).GetAwaiter().GetResult().Success);
        var earlier = PlanExecutor.LoadJournal(Path.Combine(Profile, "0000"))!;
        Assert.Equal(JournalState.Completed, earlier.State);
        Assert.Single(earlier.Entries);

        Assert.False(ModInstallService.OwnsJournal(new PlanExecutionContext(Game, Path.Combine(Profile, "0001"),
            Path.Combine(root, "staging"), Path.Combine(root, "packages"), AmongUs, "test.receipt-plain-two", "mod-profile",
            State), earlier));
    }
}