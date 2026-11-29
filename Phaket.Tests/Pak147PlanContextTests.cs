using System.ComponentModel;
using Avalonia.Headless.XUnit;
using Avalonia.Threading;
using Phaket.Core.Execution;
using Phaket.Core.Omrl;
using Phaket.Models;
using Phaket.Services;
using Phaket.ViewModels;

namespace Phaket.Tests;

// PAK-147 review: a plan on screen belongs to the pack and the game it was read for. Choosing
// another pack (or another game) drops it before anything else is offered, so the confirmation
// (or the retry) can never start a run of the previous choice, and the refusal panel never reads
// the reason of a pack that is no longer on screen.
public sealed class Pak147PlanContextTests
{
    private sealed class FakeApi : IModpackApiClient
    {
        public Task<ModpackSearchPage> SearchAsync(string gameId, string? query, string? cursor = null,
            CancellationToken cancellationToken = default) => Task.FromResult(new ModpackSearchPage([], null, false));
        public Task<ModpackDefinition?> GetAsync(string slug, CancellationToken cancellationToken = default) =>
            Task.FromResult<ModpackDefinition?>(null);
    }

    // Reports what it was asked to install: a plan from another pack must never reach it.
    private sealed class RecordingInstaller : IModpackInstallService
    {
        public List<ModpackDefinition> Prepared { get; } = [];
        public List<(ModpackDefinition Pack, ModpackInstallPlan Plan)> Installed { get; } = [];

        public Task<ModpackInstallPlan> PrepareAsync(GameCatalogItem game, ModpackDefinition pack,
            CancellationToken cancellationToken = default)
        {
            Prepared.Add(pack);
            return Task.FromResult(new ModpackInstallPlan("test", ["plan"], [], ReadyForExecution: true));
        }

        public Task<ModpackInstallResult> InstallAsync(GameCatalogItem game, ModpackDefinition pack,
            ModpackInstallPlan plan, IProgress<double>? progress = null, CancellationToken cancellationToken = default)
        {
            Installed.Add((pack, plan));
            return Task.FromResult(new ModpackInstallResult(true, "created-profile", null));
        }
    }

    // Never called by a preview this build refuses; the refusal comes first.
    private sealed class CountingProvisioner : IBaseGameSource
    {
        public int Calls { get; private set; }

        public Task<BaseGamePrepareResult> TryPrepareAsync(string store, string version, string? manifestId,
            string targetDirectory, CancellationToken ct = default, string? depotId = null)
        {
            Calls++;
            return Task.FromResult(BaseGamePrepareResult.Fail(ErrorCodes.ArtifactDownloadUnavailable));
        }
    }

    private static GameCatalogItem Game(string slug = "among-us") =>
        new(GameDefinitions.LoadAll().First(g => g.Slug == slug), "", "");

    private static ModpackDefinition Pack(string name, string gameId = "among-us") => new()
    {
        Id = name, Name = name, Author = "Local author", GameId = gameId, Version = "1.0.0",
        Items = [new ModpackMod { Name = name + " mod", Version = "1", Source = "thunderstore" }]
    };

    private static async Task SettleAsync()
    {
        for (var i = 0; i < 20; i++)
        {
            Dispatcher.UIThread.RunJobs();
            await Task.Delay(5);
        }
        Dispatcher.UIThread.RunJobs();
    }

    // A is planned and its gate is open; choosing B takes the gate away with the plan, so the
    // confirmation (now or from the retry button) cannot install A's plan over B.
    [AvaloniaFact]
    public async Task Choosing_another_pack_drops_the_plan_of_the_previous_one()
    {
        string root = TestAccounts.TempPath();
        var installer = new RecordingInstaller();
        var vm = new ModpackCatalogViewModel(Game(), root, new FakeApi(), installer, autoLoad: false);
        try
        {
            var a = Pack("Pack A");
            var b = Pack("Pack B");
            // B is a public package, so the retry button offered for it plans B itself (a local
            // pack would be the launch/editor path, not this plan).
            b.IsPublic = true;
            b.Slug = "pack-b";
            vm.SelectedPack = a;
            await vm.StartInstallCommand.ExecuteAsync(null);
            Assert.True(vm.IsPlanOpen);
            Assert.True(vm.CanConfirmPlan);

            vm.SelectedPack = b;
            Assert.False(vm.IsPlanOpen, "A's plan stayed open over B");
            Assert.False(vm.CanConfirmPlan, "A's plan could still be confirmed over B");

            // Neither the confirmation nor the retry path may install it for B.
            await vm.ConfirmInstallCommand.ExecuteAsync(null);
            await vm.RetryInstallCommand.ExecuteAsync(null);
            await SettleAsync();
            Assert.Empty(installer.Installed);
            Assert.Same(b, installer.Prepared[^1]);
            Assert.True(installer.Prepared.Count >= 2, "B's own read never reached the service");
        }
        finally
        {
            vm.Dispose();
            if (Directory.Exists(root)) Directory.Delete(root, true);
        }
    }

    // The same pack instance in another game is another question: its plan was read for the
    // previous game and is not confirmable in this one.
    [AvaloniaFact]
    public async Task Changing_the_game_drops_the_plan_read_for_the_previous_one()
    {
        string root = TestAccounts.TempPath();
        var anotherGame = Game("valheim");
        var installer = new RecordingInstaller();
        var vm = new ModpackCatalogViewModel(Game(), root, new FakeApi(), installer, autoLoad: false);
        try
        {
            // Public, so the confirmation is the only path that could start the old plan.
            var pack = Pack("Pack");
            pack.IsPublic = true;
            pack.Slug = "pack";
            vm.SelectedPack = pack;
            await vm.StartInstallCommand.ExecuteAsync(null);
            Assert.True(vm.IsPlanOpen);

            vm.Game = anotherGame;
            Assert.False(vm.IsPlanOpen, "the plan of the previous game stayed open");
            Assert.False(vm.CanConfirmPlan);
            // The plan must be dropped, not merely hidden: selecting the pack in the new game
            // finds nothing to confirm until this game plans it itself.
            vm.SelectedPack = pack;
            Assert.False(vm.CanConfirmPlan);
            await vm.ConfirmInstallCommand.ExecuteAsync(null);
            await SettleAsync();
            // The pack is not this game's (the page does not keep it selected here), so nothing
            // opens: the plan left behind is never confirmed in this game.
            Assert.False(vm.IsPlanOpen);
            Assert.Empty(installer.Installed);
        }
        finally
        {
            vm.Dispose();
            if (Directory.Exists(root)) Directory.Delete(root, true);
        }
    }

    // The fixture game has no installation, so the service answers InstallGameMissing before any
    // preview exists; the fetch refusal this test names is covered with an installed fixture by
    // Pak148MaterializationGateTests.The_catalog_refuses_the_disabled_base_fetch_with_its_own_words.
    [AvaloniaFact(Skip = "Fixture cannot reach a preview (no installation); covered by Pak148 fetch-refusal test")]
    public async Task The_refusal_is_announced_with_its_own_reason()
    {
        string root = TestAccounts.TempPath();
        var language = LocalizationService.Instance.CurrentLanguage;
        var provisioner = new CountingProvisioner();
        var service = new ModpackInstallService(Path.Combine(root, "appdata")) { BaseGameSourceOverride = provisioner };
        var game = Game();
        var vm = new ModpackCatalogViewModel(game, Path.Combine(root, "appdata"), api: null, installer: service, autoLoad: false);
        var observed = new List<string>();
        try
        {
            LocalizationService.Instance.CurrentLanguage = "pl-PL";
            vm.SelectedPack = Pack("Pack");
            // No installation here: the plan is a preview, so the refusal comes before any read.
            Assert.True(vm.CanInstallButton);
            // The detail carries both facts: the refusal (the button is gone) and the words on it.
            ((INotifyPropertyChanged)vm).PropertyChanged += (_, e) =>
            {
                if (e.PropertyName == nameof(vm.CanInstallButton) && !vm.CanInstallButton) observed.Add(vm.ReadyDescription);
            };

            await vm.StartInstallCommand.ExecuteAsync(null);
            await SettleAsync();

            Assert.False(vm.CanInstallButton);
            var reason = LocalizationService.Instance["Catalog.InstallBaseFetchUnavailable"];
            var shortReason = reason[..(reason.IndexOf(". ", StringComparison.Ordinal) + 1)];
            var announced = Assert.Single(observed);
            Assert.Equal(LocalizationService.Instance["Catalog.ReadyRefusedDescription"]
                .Replace("{reason}", shortReason, StringComparison.Ordinal), announced);
            Assert.True(vm.IsInstallRefused);
            Assert.Equal(0, provisioner.Calls);
        }
        finally
        {
            LocalizationService.Instance.CurrentLanguage = language;
            vm.Dispose();
            if (Directory.Exists(root)) Directory.Delete(root, true);
        }
    }
}