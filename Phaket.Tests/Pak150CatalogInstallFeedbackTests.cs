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
}
