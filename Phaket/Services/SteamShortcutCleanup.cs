namespace Phaket.Services;

// PAK-146 D: older builds wrote steam-shortcuts/<slug>.appid next to Phaket's state. The tagged
// shortcuts.vdf entry is authoritative now; this removes only the obsolete sidecars, silently.
internal static class SteamShortcutCleanup
{
    public static void RemoveLegacyAppIds(string appDataRoot)
    {
        if (string.IsNullOrWhiteSpace(appDataRoot)) return;
        var directory = Path.Combine(appDataRoot, "steam-shortcuts");
        try
        {
            if (!Directory.Exists(directory)) return;
            // Never follow a user-created link outside Phaket's app data.
            if ((File.GetAttributes(directory) & FileAttributes.ReparsePoint) != 0) return;
            foreach (var file in Directory.EnumerateFiles(directory, "*.appid", SearchOption.TopDirectoryOnly))
            {
                try { File.Delete(file); }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
            }
            if (!Directory.EnumerateFileSystemEntries(directory).Any()) Directory.Delete(directory);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
    }
}
