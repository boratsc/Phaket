namespace Phaket.Tests;

// PAK-146 review: package materialization is off (PackageMaterializer, the early gate in
// ModpackInstallService.PrepareAsync). Tests that need the full plan over a cached base exercise
// code that is unreachable until then; they are skipped, not deleted, and come back with it.
// shortcut: remove these Skip attributes together with the early gate and the DisabledCode refusals.
internal static class MaterializationOff
{
    public const string Reason =
        "Package materialization disabled (PAK-146 review): full plan over a cached base is unreachable until re-enable";
}
