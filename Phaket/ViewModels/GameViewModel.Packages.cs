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
    public string? Get(string gameSlug) => choices.GetValueOrDefault(gameSlug);
    public void Set(string gameSlug, string packageKey) => choices[gameSlug] = packageKey;
}

// One entry in "Grasz". Vanilla is always first; packages are grouped by their explicit id,
// sandbox root, or (for older in-place installs) the game root they modify.
public sealed class GamePackageChoice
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

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasSelectedPackage), nameof(CanPreparePackage), nameof(SelectedPackageIsReady))]
    private GamePackageChoice? selectedPackage;

    [ObservableProperty] private bool isPreparingPackage;
    [ObservableProperty] private double packageProgress;
    [ObservableProperty] private string packageProgressText = "";

    public bool HasSelectedPackage => SelectedPackage is { IsVanilla: false };
    public bool SelectedPackageIsReady => HasSelectedPackage && PackageReady(SelectedPackage!);
    public bool CanPreparePackage => HasSelectedPackage && !IsPreparingPackage && !SelectedPackageIsReady;
    public bool CanCancelPackagePreparation => IsPreparingPackage;

    partial void OnSelectedPackageChanged(GamePackageChoice? value)
    {
        packageSession?.Set(Game.Definition.Slug, value?.Key ?? "vanilla");
        StatusMessage = "";
        IsSavesSharedNoticeVisible = false;
        LastLaunch = null;
        PackageProgress = 0;
        PackageProgressText = "";
        lastPackageProgressPercent = -1;
        RefreshSteamShortcut();
        NotifyPackageCommands();
    }

    partial void OnIsPreparingPackageChanged(bool value)
    {
        OnPropertyChanged(nameof(CanCancelPackagePreparation));
        NotifyPackageCommands();
    }

    private void NotifyPackageCommands()
    {
        OnPropertyChanged(nameof(CanPreparePackage));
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
                .Where(entry => !string.IsNullOrWhiteSpace(entry.PackageId)
                    || entry.SandboxRoot is not null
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
                var root = explicitId is null
                    ? Path.GetFullPath(first.GameRoot)
                    : PathBoundary.Resolve(Path.Combine(appDataRoot, "state", "packages", Game.Definition.Slug),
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

    private bool PackageReady(GamePackageChoice package) =>
        Directory.Exists(package.Root)
        && !string.IsNullOrWhiteSpace(Game.Definition.MainExecutable)
        && File.Exists(Path.Combine(package.Root, Game.Definition.MainExecutable));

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
    // tree is missing. A second click after failure re-enters the materializer, which recovers
    // any partial-old tree left by a killed previous run.
    private async Task<bool> EnsurePackageReadyAsync(GamePackageChoice package)
    {
        if (PackageReady(package)) return true;
        if (IsPreparingPackage) return false;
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
            StatusMessage = Loc["Game.PackagePrepareCancelled"];
            return false;
        }
        catch (PhaketException ex)
        {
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
}
