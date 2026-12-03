namespace Phaket.Core.Tests;

// PAK-158: one place names Phaket's folders; large trees live under Data, earlier places stay readable.
[CollectionDefinition("AppPathsEnv", DisableParallelization = true)]
public sealed class AppPathsEnvCollection;

[Collection("AppPathsEnv")]
public sealed class Pak158AppPathsTests
{
    // PAK-149/107: a fresh account has no ~/.config yet; .NET then answers "" and settings.json
    // used to land in the working directory.
    [Fact]
    public void A_missing_xdg_config_home_still_gives_an_absolute_created_folder()
    {
        if (OperatingSystem.IsWindows()) Assert.Skip("This test requires Linux-specific paths or behavior.");
        var saved = Environment.GetEnvironmentVariable("XDG_CONFIG_HOME");
        var fresh = Path.Combine(Path.GetTempPath(), "phaket-fresh-" + Guid.NewGuid().ToString("N"), ".config");
        try
        {
            Environment.SetEnvironmentVariable("XDG_CONFIG_HOME", fresh);
            Assert.Equal(Path.Combine(fresh, "phaket"), AppPaths.Config);
            Assert.True(Directory.Exists(fresh));
        }
        finally
        {
            Environment.SetEnvironmentVariable("XDG_CONFIG_HOME", saved);
            Directory.Delete(Path.GetDirectoryName(fresh)!, true);
        }
    }

    [Fact]
    public void Large_trees_live_under_data_and_earlier_places_stay_readable()
    {
        if (OperatingSystem.IsWindows()) Assert.Skip("This test requires Linux-specific paths or behavior.");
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
