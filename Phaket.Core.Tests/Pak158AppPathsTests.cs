namespace Phaket.Core.Tests;

// PAK-158: one place names Phaket's folders; large trees live under Data, earlier places stay readable.
public sealed class Pak158AppPathsTests
{
    [Fact]
    public void Large_trees_live_under_data_and_earlier_places_stay_readable()
    {
        if (OperatingSystem.IsWindows()) return; // XDG redirect is the Linux contract under test
        var config = Environment.GetEnvironmentVariable("XDG_CONFIG_HOME")!;
        var data = Environment.GetEnvironmentVariable("XDG_DATA_HOME")!;
        Assert.Equal(Path.Combine(config, "phaket"), AppPaths.Config);
        Assert.Equal(Path.Combine(data, "phaket"), AppPaths.Data);
        Assert.Equal(Path.Combine(data, "phaket", "vanilla-cache"), AppPaths.VanillaCache);
        Assert.Contains(Path.Combine(data, "Phaket", "vanilla-cache"), AppPaths.LegacyVanillaCaches);

        Assert.Equal(Path.Combine(data, "phaket", "packages"), AppPaths.PackagesFor(AppPaths.Config));
        Assert.Equal([Path.Combine(data, "phaket", "packages"), Path.Combine(config, "phaket", "state", "packages")],
            AppPaths.PackageRootsFor(AppPaths.Config));
        Assert.Equal(Path.Combine(data, "phaket", "sandboxes"), AppPaths.SandboxesFor(AppPaths.Config));

        // A test's own app data keeps everything beside it, as before.
        Assert.Equal(Path.Combine("/tmp/x", "state", "packages"), AppPaths.PackagesFor("/tmp/x"));
        Assert.Equal(Path.Combine("/tmp/x", "sandboxes"), AppPaths.SandboxesFor("/tmp/x"));
    }
}
