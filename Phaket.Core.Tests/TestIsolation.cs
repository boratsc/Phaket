using System.Runtime.CompilerServices;

namespace Phaket.Core.Tests;

// Linux uses temporary XDG roots; Windows requires an explicitly disposable profile.
internal static class TestIsolation
{
    [ModuleInitializer]
    internal static void Isolate()
    {
        if (OperatingSystem.IsWindows())
        {
            if (Environment.GetEnvironmentVariable("PHAKET_TEST_EPHEMERAL_WINDOWS") != "1")
                throw new InvalidOperationException("Windows tests require explicit opt-in on a disposable profile. Opt-in does not isolate a real user profile.");

            var sid = System.Security.Principal.WindowsIdentity.GetCurrent().User?.Value;
            if (string.IsNullOrEmpty(sid))
                throw new InvalidOperationException("The current Windows user SID was not found.");
            using var key = Microsoft.Win32.Registry.LocalMachine.OpenSubKey($@"SOFTWARE\Microsoft\Windows NT\CurrentVersion\ProfileList\{sid}");
            var profile = key?.GetValue("ProfileImagePath") as string;
            if (string.IsNullOrWhiteSpace(profile))
                throw new InvalidOperationException("The current Windows profile was not found.");
            profile = Path.GetFullPath(Environment.ExpandEnvironmentVariables(profile)).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
            foreach (var folder in new[] { Environment.SpecialFolder.UserProfile, Environment.SpecialFolder.ApplicationData, Environment.SpecialFolder.LocalApplicationData, Environment.SpecialFolder.MyDocuments })
            {
                var path = Environment.GetFolderPath(folder, Environment.SpecialFolderOption.DoNotVerify);
                var full = string.IsNullOrWhiteSpace(path) ? "" : Path.GetFullPath(path).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
                if (!full.StartsWith(profile, StringComparison.OrdinalIgnoreCase))
                    throw new InvalidOperationException($"Windows known folder {folder} is outside the current user profile.");
            }
            if (!Path.GetFullPath(Path.GetTempPath()).TrimEnd(Path.DirectorySeparatorChar).StartsWith(profile, StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException("Windows temporary directory is outside the current user profile.");
            Phaket.Core.Platforms.SteamAdapter.RootsOverrideForTests = (os, home) =>
                os == "windows" ? [Path.Combine(home, "phaket-test-steam")] : null;
            return;
        }
        var root = Directory.CreateTempSubdirectory("phaket-tests-").FullName;
        Phaket.Core.Platforms.SteamAdapter.RootsOverrideForTests = (os, home) =>
            home == Environment.GetFolderPath(Environment.SpecialFolder.UserProfile) ? [Path.Combine(root, "steam")] : null;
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
