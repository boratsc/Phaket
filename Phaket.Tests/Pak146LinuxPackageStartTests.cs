using Avalonia.Headless.XUnit;
using Phaket.Services;
using Phaket.ViewModels;

namespace Phaket.Tests;

// Live run 2026-11-30: a Valheim package on Linux loaded no mods when its binary was started
// directly; BepInEx needs its doorstop script, and without it the native binary is the target.
public sealed class Pak146LinuxPackageStartTests
{
    [AvaloniaFact]
    public void A_linux_package_starts_through_the_bepinex_script_else_its_native_binary()
    {
        var root = Directory.CreateTempSubdirectory("phaket-start-").FullName;
        try
        {
            var game = new GameCatalogItem(GameDefinitions.LoadAll().First(g => g.Slug == "valheim"), "", "");
            var page = new GameViewModel(game, () => { }) { HostOs = "linux" };
            File.WriteAllText(Path.Combine(root, "valheim.x86_64"), "elf");
            Assert.Equal((Path.Combine(root, "valheim.x86_64"), (string?)null), page.PackageStart(root));
            File.WriteAllText(Path.Combine(root, "start_game_bepinex.sh"), "#!/bin/sh");
            var (exe, args) = page.PackageStart(root);
            Assert.Equal("/bin/sh", exe);
            Assert.Equal("\"" + Path.Combine(root, "start_game_bepinex.sh") + "\"", args);
            page.HostOs = "windows";
            Assert.Equal(Path.Combine(root, "valheim.exe"), page.PackageStart(root).Executable);
        }
        finally { Directory.Delete(root, recursive: true); }
    }
}

// Live run 2026-11-30: a pack of two Thunderstore mods was refused because each mod's recipe has
// its own "extract" into the same game root; duplicates count only inside one recipe's plan.
public sealed class Pak146ProvisionPerPlanTests
{
    private static Phaket.Core.Domain.PlannedOperation Extract(string root) =>
        new("extract", "archive.extract", root, "package://mod.zip", null, null, [], "", "", "", []);

    private static Phaket.Core.Domain.OperationPlan Plan(params Phaket.Core.Domain.PlannedOperation[] operations) =>
        new("1", new Phaket.Core.Domain.RecipeRef("mod", "1"), "i", "p", operations, [], [], false, []);

    [Fact]
    public void The_same_op_in_two_mods_passes_and_a_duplicate_within_one_plan_is_refused()
    {
        var appData = Directory.CreateTempSubdirectory("phaket-prov-").FullName;
        try
        {
            var service = new ModpackInstallService(appData);
            var cache = Path.Combine(appData, "vanilla-cache", "valheim", "steam", "1", "1");
            Assert.True(service.ProvisionIsCached(cache, "valheim", [Plan(Extract("/game")), Plan(Extract("/game"))]));
            Assert.False(service.ProvisionIsCached(cache, "valheim", [Plan(Extract("/game"), Extract("/game"))]));
        }
        finally { Directory.Delete(appData, recursive: true); }
    }
}
