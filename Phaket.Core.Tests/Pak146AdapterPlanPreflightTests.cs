using Phaket.Core.Domain;
using Phaket.Core.Execution;
using Phaket.Core.Omrl;

namespace Phaket.Core.Tests;

// PAK-146 review: DefinitionGameAdapter.ApplyPlan drives a host operation by operation, so a
// plan whose later step can never finish would still write its earlier steps. The adapter now
// refuses the WHOLE plan before Approve (which writes the journal) and before the first write,
// on the same code the executor uses. Fixtures only: temp trees, no game, no Steam, no network.
public sealed class Pak146AdapterPlanPreflightTests : IDisposable
{
    private const string Version = "2026.8.18";
    private readonly string root = Directory.CreateTempSubdirectory("pak146-adapter-").FullName;

    private string Game => Path.Combine(root, "game");
    private string Profile => Path.Combine(root, "profile");
    private string State => Path.Combine(root, "state");

    public Pak146AdapterPlanPreflightTests() => Directory.CreateDirectory(Game);

    public void Dispose()
    {
        if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
    }

    private static GameDefinition AmongUs => GameDefinitionLoader.LoadYaml(
        File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "definitions", "games", "among-us.yaml")));

    private OperationPlan MixedPlan()
    {
        foreach (var directory in new[] { Profile, State, Path.Combine(root, "staging"), Path.Combine(root, "packages") })
            Directory.CreateDirectory(directory);
        var recipe = RecipeParser.ParseYaml("""
            schemaVersion: omrl/v0alpha1
            id: test.adapter-preflight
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
        return OperationPlanner.Plan(recipe, new PlannerContext("i", "p", Game, Profile,
            Path.Combine(root, "staging"), Path.Combine(root, "packages"), AmongUs,
            new PlanFacts(OperatingSystem.IsWindows() ? "windows" : "linux", "steam", Version,
                OperationCatalog.Capabilities, _ => false, Arch: "x86")));
    }

    private DefinitionGameAdapter Adapter() => new(AmongUs, OperatingSystem.IsWindows() ? "windows" : "linux", "steam",
        Game, Profile, Path.Combine(root, "staging"), Path.Combine(root, "packages"), _ => throw new InvalidOperationException(),
        State);

    private PlanExecutor Host() => new(new PlanExecutionContext(Game, Profile, Path.Combine(root, "staging"),
        Path.Combine(root, "packages"), AmongUs, "test.adapter-preflight", "p", State));

    private string Plugins => Path.Combine(Game, "BepInEx", "plugins");

    // The operation in front of the provision is a real, runnable step: without the preflight it
    // would create its directory before the provision failed. Refused before Approve, so no
    // journal file is written either.
    [Fact]
    public void Adapter_refuses_the_whole_plan_before_approve_and_before_any_operation()
    {
        var plan = MixedPlan();
        Assert.Contains(plan.Operations, o => o.Kind == "directory.ensure");
        Assert.Contains(plan.Operations, o => o.Kind == "game.provision");

        var error = Assert.ThrowsAsync<PhaketException>(() =>
            Adapter().ApplyPlan(plan, Host(), TestContext.Current.CancellationToken)).GetAwaiter().GetResult();

        Assert.Equal(PackageMaterializer.DisabledCode, error.Error.Code);
        Assert.False(Directory.Exists(Plugins), "no operation ran");
        Assert.False(File.Exists(Path.Combine(Profile, "journal.json")), "Approve was never reached");
    }

    // The adapter's own check, not the host's: a host that would accept anything sees no call.
    [Fact]
    public void Adapter_does_not_even_ask_the_host_to_approve()
    {
        var host = new CountingHost();

        var error = Assert.ThrowsAsync<PhaketException>(() =>
            Adapter().ApplyPlan(MixedPlan(), host, TestContext.Current.CancellationToken)).GetAwaiter().GetResult();

        Assert.Equal(PackageMaterializer.DisabledCode, error.Error.Code);
        Assert.Equal(0, host.Calls);
    }

    // An earlier transaction's journal is a file the adapter's Approve would overwrite. Refused
    // before it: the Completed journal and its single entry stay exactly as they were.
    [Fact]
    public void Adapter_leaves_an_earlier_completed_journal_untouched()
    {
        Directory.CreateDirectory(Path.Combine(root, "staging"));
        Directory.CreateDirectory(Path.Combine(root, "packages"));
        var plain = OperationPlanner.Plan(RecipeParser.ParseYaml("""
            schemaVersion: omrl/v0alpha1
            id: test.adapter-plain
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
            """), new PlannerContext("i", "p", Game, Profile, Path.Combine(root, "staging"),
            Path.Combine(root, "packages"), AmongUs, new PlanFacts("linux", "steam", Version,
                OperationCatalog.Capabilities, _ => false, Arch: "x86")));
        new InstallOrchestrator(Host()).Run(plain);
        var journalPath = Path.Combine(Profile, "journal.json");
        var before = File.ReadAllText(journalPath);
        Assert.Equal(JournalState.Completed, PlanExecutor.LoadJournal(Profile)!.State);

        var error = Assert.ThrowsAsync<PhaketException>(() =>
            Adapter().ApplyPlan(MixedPlan(), Host(), TestContext.Current.CancellationToken)).GetAwaiter().GetResult();

        Assert.Equal(PackageMaterializer.DisabledCode, error.Error.Code);
        Assert.Equal(before, File.ReadAllText(journalPath));
        Assert.Single(PlanExecutor.LoadJournal(Profile)!.Entries);
    }

    // The plan record is not immutable: a caller can hand in a mutable List under Operations and
    // append to it. The adapter freezes the operations once, before its own check, so the check
    // and the run below can never disagree about what the plan contains.
    [Fact]
    public void Adapter_refuses_a_plan_whose_list_carries_a_provision()
    {
        var plain = PlainPlan("test.adapter-mutated", "game://BepInEx/plugins");
        var list = new List<PlannedOperation>(plain.Operations);
        list.Add(Provision());
        var host = new CountingHost();

        var error = Assert.ThrowsAsync<PhaketException>(() =>
            Adapter().ApplyPlan(plain with { Operations = list }, host, TestContext.Current.CancellationToken))
            .GetAwaiter().GetResult();

        Assert.Equal(PackageMaterializer.DisabledCode, error.Error.Code);
        Assert.Equal(0, host.Calls);
        Assert.False(Directory.Exists(Plugins), "no operation ran");
    }

    // The caller's own list is not the one the adapter checks and runs: growing it during Approve
    // cannot change what the host was asked to approve or execute.
    [Fact]
    public void Adapter_runs_its_frozen_operations_even_if_the_callers_list_changes_during_approve()
    {
        var plain = PlainPlan("test.adapter-grow", "game://BepInEx/plugins");
        // The same list the plan looks at, so the mutation happens where a caller could really do it.
        var plan = plain with { Operations = new List<PlannedOperation>(plain.Operations) };
        var host = new MutatingHost((List<PlannedOperation>)plan.Operations, Host());

        var journal = Adapter().ApplyPlan(plan, host, TestContext.Current.CancellationToken).GetAwaiter().GetResult();

        Assert.Equal(JournalState.Completed, journal.State);
        Assert.Equal(1, host.Executed);
        Assert.DoesNotContain(journal.Entries, entry => entry.Intent.Kind == "game.provision");
        Assert.Contains((List<PlannedOperation>)plan.Operations, operation => operation.Kind == "game.provision");
        Assert.True(Directory.Exists(Plugins));
    }

    // A host that mutates what it was handed must not change what the adapter runs: the plan is
    // snapshotted into a copy with fresh lists and read-only dictionaries, so the host has no
    // mutable object in common with the caller's plan.
    [Fact]
    public void Adapter_gives_the_host_no_mutable_list_or_dictionary_in_common_with_the_caller()
    {
        var plain = PlainPlan("test.adapter-snapshot", "game://BepInEx/plugins");
        var list = new List<PlannedOperation>(plain.Operations);
        var plan = plain with { Operations = list };
        var host = new TamperingHost(Host());

        var journal = Adapter().ApplyPlan(plan, host, TestContext.Current.CancellationToken).GetAwaiter().GetResult();

        Assert.Equal(JournalState.Completed, journal.State);
        Assert.NotSame(plan.Operations, host.Approved!.Operations);
        Assert.NotSame(plan.Operations[0], host.Approved.Operations[0]);
        Assert.IsAssignableFrom<IReadOnlyDictionary<string, string>>(host.Approved.Operations[0].Parameters);
        // ReadOnlyDictionary is an IDictionary whose writes throw; TamperingHost asserts the throw.
        Assert.IsType<System.Collections.ObjectModel.ReadOnlyDictionary<string, string>>(host.Approved.Operations[0].Parameters);
        Assert.NotNull(host.ParametersUnderneath);
        Assert.NotSame(plan.Operations[0].Parameters, host.ParametersUnderneath);
        // The host only ever sees the snapshot: the caller's list is untouched and no provision
        // entry reached the journal.
        Assert.DoesNotContain(list, operation => operation.Kind == "game.provision");
        Assert.DoesNotContain(journal.Entries, entry => entry.Intent.Kind == "game.provision");
        Assert.True(Directory.Exists(Plugins));
    }

    private static PlannedOperation Provision() =>
        new("provision", "game.provision", "vanilla", null, null, null, [], "none", "none", "none", [],
            new Dictionary<string, string> { ["store"] = "steam", ["version"] = Version });

    private OperationPlan PlainPlan(string recipeId, string target)
    {
        foreach (var directory in new[] { Profile, State, Path.Combine(root, "staging"), Path.Combine(root, "packages") })
            Directory.CreateDirectory(directory);
        var recipe = RecipeParser.ParseYaml("""
            schemaVersion: omrl/v0alpha1
            id: RECIPE_ID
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
            """.Replace("RECIPE_ID", recipeId));
        return OperationPlanner.Plan(recipe, new PlannerContext("i", "p", Game, Profile,
            Path.Combine(root, "staging"), Path.Combine(root, "packages"), AmongUs,
            new PlanFacts(OperatingSystem.IsWindows() ? "windows" : "linux", "steam", Version,
                OperationCatalog.Capabilities, _ => false, Arch: "x86")));
    }

    // Receives the plan the adapter really runs and tampers with every mutable object it can
    // reach: its Operations list (if mutable), its Parameters dictionary, and the underlying
    // dictionary behind a read-only wrapper. None of it may reach the run.
    private sealed class TamperingHost(PlanExecutor inner) : IPlanExecutorHost
    {
        public OperationPlan? Approved;
        public object? ParametersUnderneath;

        public ExecutionJournal Approve(OperationPlan plan)
        {
            Approved = plan;
            if (plan.Operations is List<PlannedOperation> mutable) mutable.Add(Provision());
            if (plan.Operations[0].Parameters is { } parameters)
            {
                if (parameters is IDictionary<string, string> writable)
                    Assert.Throws<NotSupportedException>(() => writable["added"] = "x");
                // Runtime type visited, not a member named through its interface (that would
                // require the exact type on the static side to compile).
                ParametersUnderneath = ((object)parameters).GetType()
                    .GetField("m_dictionary", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)
                    ?.GetValue(parameters);
            }
            return inner.Approve(plan);
        }

        public ExecutionJournal ExecuteOperation(OperationPlan plan, ExecutionJournal journal, string opId) =>
            inner.ExecuteOperation(plan, journal, opId);

        public ExecutionJournal Complete(OperationPlan plan, ExecutionJournal journal) => inner.Complete(plan, journal);
        public ExecutionJournal Rollback(ExecutionJournal journal) => inner.Rollback(journal);
        public VerificationResult VerifyPlan(OperationPlan plan) => inner.VerifyPlan(plan);
    }

    // A real executor approves (journal written); the caller's list grows during Approve. The
    // adapter's own frozen snapshot is what it then executes, so the appended provision never runs.
    private sealed class MutatingHost(List<PlannedOperation> callerList, PlanExecutor inner) : IPlanExecutorHost
    {
        public int Executed;

        public ExecutionJournal Approve(OperationPlan plan)
        {
            var journal = inner.Approve(plan);
            callerList.Add(Provision());
            return journal;
        }

        public ExecutionJournal ExecuteOperation(OperationPlan plan, ExecutionJournal journal, string opId)
        {
            Executed++;
            return inner.ExecuteOperation(plan, journal, opId);
        }

        public ExecutionJournal Complete(OperationPlan plan, ExecutionJournal journal) => inner.Complete(plan, journal);
        public ExecutionJournal Rollback(ExecutionJournal journal) => inner.Rollback(journal);
        public VerificationResult VerifyPlan(OperationPlan plan) => inner.VerifyPlan(plan);
    }

    private sealed class CountingHost : IPlanExecutorHost
    {
        public int Calls;

        public ExecutionJournal Approve(OperationPlan plan)
        {
            Calls++;
            throw new InvalidOperationException("the host must not be asked");
        }

        public ExecutionJournal ExecuteOperation(OperationPlan plan, ExecutionJournal journal, string opId)
        {
            Calls++;
            throw new InvalidOperationException("the host must not be asked");
        }

        public ExecutionJournal Complete(OperationPlan plan, ExecutionJournal journal)
        {
            Calls++;
            throw new InvalidOperationException("the host must not be asked");
        }

        public ExecutionJournal Rollback(ExecutionJournal journal)
        {
            Calls++;
            throw new InvalidOperationException("the host must not be asked");
        }

        public VerificationResult VerifyPlan(OperationPlan plan)
        {
            Calls++;
            throw new InvalidOperationException("the host must not be asked");
        }
    }
}