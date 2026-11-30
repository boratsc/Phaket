using System.Runtime.CompilerServices;

namespace Phaket.Core.Tests;

// Tests never read or write the user's real app data or /tmp: every default root the app derives
// from XDG_* (ApplicationData, LocalApplicationData) and Path.GetTempPath() points into one
// throw-away directory for this test run (leak found 2026-11-30: backups/profiles in ~/.config/phaket).
internal static class TestIsolation
{
    [ModuleInitializer]
    internal static void Isolate()
    {
        if (OperatingSystem.IsWindows()) return; // shortcut: Windows roots come from the registry, not env; isolate there when CI runs tests on Windows.
        var root = Directory.CreateTempSubdirectory("phaket-tests-").FullName;
        foreach (var (name, sub) in new[] { ("XDG_CONFIG_HOME", "config"), ("XDG_DATA_HOME", "data"), ("XDG_CACHE_HOME", "cache"), ("TMPDIR", "tmp") })
        {
            var path = Path.Combine(root, sub);
            Directory.CreateDirectory(path);
            Environment.SetEnvironmentVariable(name, path);
        }
        AppDomain.CurrentDomain.ProcessExit += (_, _) =>
        {
            try { Directory.Delete(root, recursive: true); } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        };
    }
}
