using Phaket.Core.Execution;
using Phaket.Core.Omrl;

namespace Phaket.Core.Tests;

// PAK-161: an unreadable install registry reads as empty but is never overwritten by the next write.
public sealed class Pak161SwallowedErrorsTests
{
    [Fact]
    public void An_unreadable_registry_is_shown_empty_and_never_overwritten()
    {
        var root = Directory.CreateTempSubdirectory("pak161-").FullName;
        try
        {
            var path = Path.Combine(root, "installs.json");
            File.WriteAllText(path, "[{ not json");
            var registry = new InstallRegistry(path);
            Assert.Empty(registry.All());
            var refused = Assert.Throws<PhaketException>(() => registry.Add(new InstalledRecipe(
                "r", "1", "valheim", "steam", "/g", "/p", "/s", "/st", null, DateTimeOffset.UnixEpoch)));
            Assert.Equal(ErrorCodes.ValidationFailed, refused.Error.Code);
            Assert.Equal("[{ not json", File.ReadAllText(path));
        }
        finally { Directory.Delete(root, true); }
    }
}
