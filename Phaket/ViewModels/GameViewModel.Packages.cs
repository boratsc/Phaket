using System.Collections.ObjectModel;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Phaket.Core.Execution;
using Phaket.Core.Omrl;
using Phaket.Services;

namespace Phaket.ViewModels;

// In-memory only: one shell session remembers the last package per game, never a global setting.
public sealed class PackageSessionState
{
    private readonly Dictionary<string, string> choices = new(StringComparer.Ordinal);
    private readonly string? path;

    // Without a file the choice lasts for this session; with one it survives a restart.
    public PackageSessionState(string? path = null)
    {
        this.path = path;
        if (path is null || !File.Exists(path)) return;
        try
        {
            foreach (var (game, key) in System.Text.Json.JsonSerializer.Deserialize<Dictionary<string, string>>(File.ReadAllText(path)) ?? [])
                choices[game] = key;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Text.Json.JsonException) { }
    }

    public string? Get(string gameSlug) => choices.GetValueOrDefault(gameSlug);

    public void Set(string gameSlug, string packageKey)
    {
        choices[gameSlug] = packageKey;
        if (path is null) return;
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            var temp = path + ".tmp";
            File.WriteAllText(temp, System.Text.Json.JsonSerializer.Serialize(choices));
            File.Move(temp, path, overwrite: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }
}

// One entry in "Grasz". Vanilla is always first; packages are grouped by their explicit id,
// sandbox root, or (for older in-place installs) the game root they modify.
public sealed partial class GamePackageChoice : CommunityToolkit.Mvvm.ComponentModel.ObservableObject
{
    public GamePackageChoice(bool isVanilla, string key, string name, string root,
        string? cacheDirectory, IReadOnlyList<InstalledRecipe> entries)
    {
        IsVanilla = isVanilla;
        Key = key;
        Name = name;
        Root = root;
        CacheDirectory = cacheDirectory;
        Entries = entries;
    }

    public bool IsVanilla { get; }
    public string Key { get; }
    public string Name { get; }
    public string Root { get; }
    public string? CacheDirectory { get; }
    public IReadOnlyList<InstalledRecipe> Entries { get; }
    // PAK-150 (mockup 02): one row per package in "Your packages".
    [CommunityToolkit.Mvvm.ComponentModel.ObservableProperty] private bool isSelected;
    public string DisplayName => IsVanilla ? LocalizationService.Instance["Game.Package.Vanilla"] : Name;
    public string Summary => IsVanilla ? LocalizationService.Instance["Game.Package.VanillaHint"] : GameCatalogItem.ModsText(Mods.Count);
    public IReadOnlyList<string> Mods => Entries.Select(e => e.ModFullName.Length > 0 ? e.ModFullName : e.RecipeId).Distinct().ToArray();
    public string Label => IsVanilla
        ? LocalizationService.Instance["Game.Vanilla"]
        : LocalizationService.Instance["Game.PackageLabel"].Replace("{name}", Name, StringComparison.Ordinal);
}

public partial class GameViewModel
{
    internal delegate Task<IReadOnlyList<string>> PackageMaterializerDelegate(
        string source, string target, IProgress<(long copiedBytes, long totalBytes)> progress, CancellationToken ct);

    // Tests replace only the I/O boundary; production always calls PackageMaterializer.
    internal PackageMaterializerDelegate? MaterializerOverride { get; set; }
    private CancellationTokenSource? packageCancellation;
    private int lastPackageProgressPercent = -1;

    public ObservableCollection<GamePackageChoice> PackageChoices { get; } = [];
    public bool HasPackages => PackageChoices.Count > 1;

    private GamePackageChoice? selectedPackage;

    public GamePackageChoice? SelectedPackage
    {
        get => selectedPackage;
        // SelectableItem ignores a selection that is not one of its own items; the fallback
        // listener would then only close the drop-down here while the page kept the old version.
        set
        {
            if (value is not null && !PackageChoices.Contains(value)) return;
            if (!SetProperty(ref selectedPackage, value)) return;
            foreach (var choice in PackageChoices) choice.IsSelected = ReferenceEquals(choice, value);
            OnPropertyChanged(nameof(HasSelectedPackage));
            OnPropertyChanged(nameof(SelectedPackageIsReady));
            OnPropertyChanged(nameof(PackageStateText));
            OnPropertyChanged(nameof(CanAddSteamShortcut));
            packageSession?.Set(Game.Definition.Slug, value?.Key ?? "vanilla");
            StatusMessage = "";
            IsSavesSharedNoticeVisible = false;
            LastLaunch = null;
            PackageProgress = 0;
            PackageProgressText = "";
            lastPackageProgressPercent = -1;
            RefreshSteamShortcut();
            NotifyPackageCommands();
            NotifyLaunchAvailability();
        }
    }

    // The "Choose" button of a package row.
    [RelayCommand]
    private void SelectPackage(GamePackageChoice? choice)
    {
        if (choice is not null && !IsPreparingPackage) SelectedPackage = choice;
    }

    [ObservableProperty] private bool isPreparingPackage;
    [ObservableProperty] private double packageProgress;
    [ObservableProperty] private string packageProgressText = "";

    public bool HasSelectedPackage => SelectedPackage is { IsVanilla: false };
    public bool SelectedPackageIsReady => HasSelectedPackage && PackageReady(SelectedPackage!);
    public bool CanPreparePackage => HasSelectedPackage && !IsPreparingPackage && !SelectedPackageIsReady;
    // Adding a shortcut to a Windows-only package would only create an entry that does not run
    // here. Removing an existing one stays open everywhere: the page must always be able to
    // take back what it wrote — the entry exists, whatever the selection is now.
    public bool CanAddSteamShortcut => HasSteamShortcut || !(NeedsProton && HasSelectedPackage);
    public bool CanCancelPackagePreparation => IsPreparingPackage;

    partial void OnIsPreparingPackageChanged(bool value)
    {
        OnPropertyChanged(nameof(CanCancelPackagePreparation));
        NotifyPackageCommands();
    }

    private void NotifyPackageCommands()
    {
        OnPropertyChanged(nameof(CanPreparePackage));
        OnPropertyChanged(nameof(SelectedPackageIsReady));
        OnPropertyChanged(nameof(PackageStateText));
        PreparePackageCommand.NotifyCanExecuteChanged();
        CancelPackagePreparationCommand.NotifyCanExecuteChanged();
    }

    // Called once when the game page opens. A normal recipe install has its own profile root,
    // so it is a managed choice; an entry pointing at the vanilla root with no separate profile
    // is not. Explicit PAK-146 package ids always win, including before their tree exists.
    internal void LoadPackages()
    {
        PackageChoices.Clear();
        PackageChoices.Add(new GamePackageChoice(true, "vanilla",
            LocalizationService.Instance["Game.Vanilla"], "", null, []));

        if (Game.IsInstalled)
        {
            var vanillaRoot = Game.SelectedInstallation?.RootPath ?? "";
            var registry = new InstallRegistry(Path.Combine(appDataRoot, "installs.json"));
            var entries = registry.ForGame(Game.Definition.Slug)
                // A sandbox is a test folder holding only the mod files, never a playable copy of
                // the game (live 2026-11-30: it showed up as a package named after its loader).
                .Where(entry => entry.SandboxRoot is null)
                .Where(entry => !string.IsNullOrWhiteSpace(entry.PackageId)
                    || !SamePath(entry.GameRoot, vanillaRoot)
                    || !SamePath(entry.ProfileRoot, entry.GameRoot))
                // A deleted legacy in-place install is not a manageable package. An explicit
                // package stays listed because its tree is materialized under state/packages.
                .Where(entry => !string.IsNullOrWhiteSpace(entry.PackageId) || Directory.Exists(entry.GameRoot))
                .ToArray();
            var comparison = OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;
            foreach (var group in entries.GroupBy(PackageKey, comparison))
            {
                var first = group.First();
                var explicitId = group.Select(entry => entry.PackageId)
                    .FirstOrDefault(id => !string.IsNullOrWhiteSpace(id));
                var name = group.Select(entry => entry.PackageName)
                    .FirstOrDefault(value => !string.IsNullOrWhiteSpace(value))
                    ?? first.ModFullName
                    ?? (explicitId ?? Path.GetFileName(first.GameRoot));
                var caches = group.Select(entry => entry.VanillaCacheDirectory)
                    .Where(path => !string.IsNullOrWhiteSpace(path))
                    .Select(path => path!)
                    .Distinct(comparison)
                    .ToArray();
                // PAK-158: a package tree lives under Data now and under the config folder in earlier
                // builds; the one its records name is used when it is in either, else today's place.
                var root = explicitId is null
                    ? Path.GetFullPath(first.GameRoot)
                    : Phaket.Core.AppPaths.PackageRootsFor(appDataRoot)
                        .Select(packages => PathBoundary.Resolve(Path.Combine(packages, Game.Definition.Slug), SafePackageKey(explicitId)))
                        .FirstOrDefault(candidate => SamePath(candidate, first.GameRoot))
                      ?? PathBoundary.Resolve(Path.Combine(Phaket.Core.AppPaths.PackagesFor(appDataRoot), Game.Definition.Slug),
                        SafePackageKey(explicitId));
                PackageChoices.Add(new GamePackageChoice(false, group.Key, name, root,
                    caches.Length == 1 ? caches[0] : null, group.ToArray()));
            }
        }

        var remembered = packageSession?.Get(Game.Definition.Slug);
        SelectedPackage = PackageChoices.FirstOrDefault(choice => choice.Key == remembered) ?? PackageChoices[0];
        OnPropertyChanged(nameof(HasPackages));
        NotifyPackageCommands();
    }

    private string PackageKey(InstalledRecipe entry)
    {
        if (!string.IsNullOrWhiteSpace(entry.PackageId)) return "package:" + entry.PackageId;
        if (entry.SandboxRoot is not null) return "sandbox:" + Path.GetFullPath(entry.SandboxRoot);
        return "game:" + Path.GetFullPath(entry.GameRoot);
    }

    private static string SafePackageKey(string value) =>
        value.Length > 0 && char.IsAsciiLetterOrDigit(value[0])
            && value.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_' or '.')
            ? value
            : Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(value)))[..24];

    // A package counts as ready only where its tree is, plus the file that proves it complete:
    // a plain tree (not a link to someone else's) holding the game's binary for this OS.
    private bool PackageReady(GamePackageChoice package) =>
        Directory.Exists(package.Root) && new DirectoryInfo(package.Root).LinkTarget is null
        && Game.Definition.HasExecutable(package.Root, HostOs);

    private static bool SamePath(string left, string right)
    {
        if (string.IsNullOrWhiteSpace(left) || string.IsNullOrWhiteSpace(right))
            return string.IsNullOrWhiteSpace(left) && string.IsNullOrWhiteSpace(right);
        try
        {
            var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
            return string.Equals(Path.GetFullPath(left).TrimEnd(Path.DirectorySeparatorChar),
                Path.GetFullPath(right).TrimEnd(Path.DirectorySeparatorChar), comparison);
        }
        catch (Exception e) when (e is ArgumentException or IOException or UnauthorizedAccessException)
        {
            return string.Equals(left, right, StringComparison.Ordinal);
        }
    }

    [RelayCommand(CanExecute = nameof(CanPreparePackage))]
    private async Task PreparePackageAsync()
    {
        if (SelectedPackage is not { IsVanilla: false } package || IsPreparingPackage) return;
        await EnsurePackageReadyAsync(package);
    }

    [RelayCommand(CanExecute = nameof(CanCancelPackagePreparation))]
    private void CancelPackagePreparation() => packageCancellation?.Cancel();

    // "Graj" calls this too: choosing a package never silently falls back to vanilla when its
    // tree is missing, and nothing here rebuilds, adopts or deletes a tree that is already there.
    // PAK-146 E: an existing folder without the exe is NOT rebuilt. The package lives there
    // together with .phaket-home (the once-seeded saves), which a materialization would swap out;
    // what is on disk is said once and nothing is touched.
    private async Task<bool> EnsurePackageReadyAsync(GamePackageChoice package)
    {
        if (PackageReady(package)) return true;
        if (IsPreparingPackage) return false;
        // PAK-146 E: a folder that exists without the exe is not rebuilt. The package lives there
        // with .phaket-home (the once-seeded saves) and the mods; a materialization would swap the
        // whole tree out, so nothing is written and the page says why.
        if (Directory.Exists(package.Root))
        {
            System.Diagnostics.Trace.WriteLine($"phaket: package tree without executable left untouched: {package.Root}");
            StatusMessage = package.CacheDirectory is null ? Loc["Game.PackageFilesMissing"]
                : Loc["Game.PackageFilesMissingRepair"];
            return false;
        }
        var source = package.CacheDirectory;
        if (string.IsNullOrWhiteSpace(source) || !Directory.Exists(source))
        {
            StatusMessage = Loc["Game.PackageCacheMissing"];
            return false;
        }

        IsPreparingPackage = true;
        PackageProgress = 0;
        PackageProgressText = "";
        lastPackageProgressPercent = -1;
        StatusMessage = "";
        using var cts = new CancellationTokenSource();
        packageCancellation = cts;
        var progress = new Progress<(long copiedBytes, long totalBytes)>(ReportPackageProgress);
        var prepared = false;
        try
        {
            PackageMaterializerDelegate materialize = MaterializerOverride
                ?? ((from, to, reporter, ct) => PackageMaterializer.MaterializeAsync(from, to, reporter, ct));
            await Task.Run(() => materialize(source, package.Root, progress, cts.Token), cts.Token);
            prepared = true;
            StatusMessage = Loc["Game.PackageReady"];
            RefreshSteamShortcut();
            return true;
        }
        catch (OperationCanceledException)
        {
            // The user stopped the run: that is the one thing the page says, and no tree exists.
            StatusMessage = Loc["Game.PackagePrepareCancelled"];
            return false;
        }
        catch (PhaketException ex)
        {
            // A refusal keeps its own code and is said in Core's own bilingual words; saying it as
            // "cancelled" would hide a feature that does not work in this build.
            System.Diagnostics.Trace.WriteLine($"phaket: package preparation refused: {ex.Error.Code}");
            StatusMessage = ex.LocalizedMessage(Loc.CurrentLanguage);
            return false;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException)
        {
            System.Diagnostics.Trace.WriteLine($"phaket: package preparation failed: {e}");
            StatusMessage = Loc["Game.PackagePrepareFailed"];
            return false;
        }
        finally
        {
            packageCancellation = null;
            IsPreparingPackage = false;
            if (!prepared)
            {
                PackageProgress = 0;
                PackageProgressText = "";
                lastPackageProgressPercent = -1;
            }
            NotifyPackageCommands();
        }
    }

    private void ReportPackageProgress((long copiedBytes, long totalBytes) value)
    {
        if (!IsPreparingPackage) return;
        var percent = value.totalBytes <= 0 ? 100 : (int)Math.Round(value.copiedBytes * 100d / value.totalBytes);
        if (percent == lastPackageProgressPercent && value.copiedBytes != value.totalBytes) return;
        lastPackageProgressPercent = percent;
        PackageProgress = Math.Clamp(percent, 0, 100);
        PackageProgressText = string.Format(CultureInfo.CurrentCulture, "{0:N0} B / {1:N0} B",
            value.copiedBytes, value.totalBytes);
    }

    // A selected package is said once: the exe is the one file that proves it is complete. Vanilla
    // is never said here — it runs through Steam, also when the game is Windows-only (Steam has Proton).
    public string PackageStateText => SelectedPackage switch
        {
            { IsVanilla: false } when NeedsProton && !IsEpicInstallation => Loc["Game.WindowsOnly"],
            { IsVanilla: false } package when !PackageReady(package) =>
                package.CacheDirectory is null ? Loc["Game.PackageFilesMissing"] : Loc["Game.PackageFilesMissingRepair"],
            _ => "",
        };
}
