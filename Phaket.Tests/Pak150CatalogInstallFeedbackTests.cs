using Avalonia.Headless.XUnit;
using Phaket.Core.Omrl;
using Phaket.Services;
using Phaket.ViewModels;

namespace Phaket.Tests;

// PAK-150 bug report ("Install does nothing" for Town of Us Mira): a coded refusal while the plan
// is prepared says its own words, not only the generic "could not prepare".
public class Pak150CatalogInstallFeedbackTests
{
    [AvaloniaFact]
    public async Task A_catalog_refusal_while_preparing_names_its_reason()
    {
        var previous = LocalizationService.Instance.CurrentLanguage;
        LocalizationService.Instance.CurrentLanguage = "pl-PL";
        try
        {
            var vm = new ModCatalogViewModel("among-us", Path.GetTempPath(), autoSync: false);
            vm.PrepareOverride = (_, _, _, _, _) => throw new PhaketException(ErrorCodes.CatalogSignatureUnknownKey, ("keyId", "deadbeef00000000"));
            await vm.BeginInstallAsync("SusModder-Town of Us Mira", "1.7.9", new InstallTarget("", "steam", true, "x64"));
            Assert.StartsWith(LocalizationService.Instance["ModInstall.PrepareFailed"], vm.InstallStatus);
            Assert.Contains("deadbeef00000000", vm.InstallStatus);
            Assert.False(vm.IsPreparing);
            Assert.False(vm.HasPreview);
        }
        finally { LocalizationService.Instance.CurrentLanguage = previous; }
    }

    // A refused run (e.g. package preparation switched off in this build) wrote nothing: its answer
    // is the refusal alone, never "no copy of your saves, but you can keep playing".
    [AvaloniaFact]
    public async Task A_refused_install_says_only_why_and_nothing_about_save_copies()
    {
        var root = Directory.CreateTempSubdirectory("phaket-pak150-refused-").FullName;
        var previous = LocalizationService.Instance.CurrentLanguage;
        LocalizationService.Instance.CurrentLanguage = "pl-PL";
        try
        {
            var sandbox = Path.Combine(root, "sandbox");
            var vm = new ModCatalogViewModel("among-us", root, autoSync: false) { Endpoint = "http://127.0.0.1:1" };
            vm.PrepareOverride = (_, _, _, target, _) => Task.FromResult(new InstallPreparation("among-us", "Owner-Mod", "2.0", "", target,
                [new Phaket.Core.Domain.OperationPlan("1", new Phaket.Core.Domain.RecipeRef("mod", "2"), "i", "p",
                    [new Phaket.Core.Domain.PlannedOperation("op", "copy", "game://plugins/Mod.dll", null, null, null, [], "", "", "", [])], [], [], false, [])],
                [], [], [new InstallPreview("Owner-Mod", "2.0", ["plugins/Mod.dll"], 42)],
                sandbox, Path.Combine(sandbox, "profile"), Path.Combine(sandbox, "staging"), Path.Combine(sandbox, "state"), ""));
            vm.ExecuteOverride = (_, _, _, _) => Task.FromResult(new InstallOutcome(false, "PACKAGE_MATERIALIZATION_DISABLED", []));
            await vm.BeginInstallAsync("Owner-Mod", "2.0", new InstallTarget("", "steam", true, "x64"));
            vm.PlanAccepted = true;
            await vm.ExecuteInstallCommand.ExecuteAsync(null);
            var loc = LocalizationService.Instance;
            Assert.Equal(ErrorMessages.Format("PACKAGE_MATERIALIZATION_DISABLED", "pl-PL"), vm.InstallStatus);
            Assert.DoesNotContain(loc["SaveBackup.NotCopiedWarning"], vm.InstallStatus, StringComparison.Ordinal);
        }
        finally { LocalizationService.Instance.CurrentLanguage = previous; Directory.Delete(root, true); }
    }
}
