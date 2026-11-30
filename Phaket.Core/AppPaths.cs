namespace Phaket.Core;

// PAK-158: the one place Phaket's own folders are named. Config is small user state (settings,
// registries, profiles); Data holds the large trees (vanilla cache, package trees, sandboxes,
// covers) outside the config folder that backups and dotfile sync often cover. Both are read at
// call time, so an XDG/TMP redirect (tests) applies. Older locations are only ever read.
public static class AppPaths
{
    // Create: without it .NET answers "" for a missing ~/.config (or XDG_CONFIG_HOME) and every
    // file below would land in the working directory (PAK-149/107).
    public static string Config => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData, Environment.SpecialFolderOption.Create), "phaket");
    public static string Data => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData, Environment.SpecialFolderOption.Create), "phaket");

    public static string VanillaCache => Path.Combine(Data, "vanilla-cache");

    // Where earlier builds put the vanilla cache; read so nothing fetched before is fetched again.
    public static IReadOnlyList<string> LegacyVanillaCaches =>
    [
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData, Environment.SpecialFolderOption.Create), "Phaket", "vanilla-cache"),
        Path.Combine(Config, "vanilla-cache"),
    ];

    // The default app data (the user's) keeps package trees and sandboxes under Data; any other
    // root (a test's temp folder) keeps them beside it, as before.
    public static bool IsDefaultRoot(string appDataRoot) => SamePath(appDataRoot, Config);

    public static string PackagesFor(string appDataRoot) =>
        IsDefaultRoot(appDataRoot) ? Path.Combine(Data, "packages") : Path.Combine(appDataRoot, "state", "packages");

    // Every root a package tree may live in: the current one first, then where earlier builds put them.
    public static IReadOnlyList<string> PackageRootsFor(string appDataRoot) =>
        IsDefaultRoot(appDataRoot) ? [PackagesFor(appDataRoot), Path.Combine(Config, "state", "packages")] : [PackagesFor(appDataRoot)];

    public static string SandboxesFor(string appDataRoot) =>
        IsDefaultRoot(appDataRoot) ? Path.Combine(Data, "sandboxes") : Path.Combine(appDataRoot, "sandboxes");

    // Games Phaket installs from a store (Steam via DepotDownloader) when the user picks no folder.
    public static string GamesLibrary => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Games", "Phaket");

    private static bool SamePath(string left, string right) =>
        string.Equals(Path.TrimEndingDirectorySeparator(Path.GetFullPath(left)), Path.TrimEndingDirectorySeparator(Path.GetFullPath(right)),
            OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal);
}
