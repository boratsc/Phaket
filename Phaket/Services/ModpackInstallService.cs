using System.Net.Http;
using System.Security.Cryptography;
using Phaket.Core.Accounts;
using Phaket.Core.Catalog;
using Phaket.Core.Execution;
using Phaket.Core.Mods;
using Phaket.Core.Omrl;
using Phaket.Core.Platforms;
using Phaket.ViewModels;

namespace Phaket.Services;

public sealed record ModpackInstallPlan(string Target, IReadOnlyList<string> Steps,
    IReadOnlyList<InstallPreparation> Preparations, string? BlockReason = null, bool ReadyForExecution = false,
    ModpackSourceInstallPlan? SourcePlan = null, ModpackSourceInstallContext? SourceContext = null,
    string? ProfileId = null, IReadOnlyList<string>? WarningCodes = null,
    // PAK-146 D: the installation is replaced by a package tree prepared from the verified
    // vanilla cache. These are the package id, its tree, the executor's ledger beside it
    // (PackageStateRoot), the cache it came from and the version the installation was verified as.
    string? PackageId = null, string? PackageGameRoot = null, string? VanillaCacheDirectory = null,
    string? BaseVersion = null, string? PackageStateRoot = null,
    // PAK-146: the exact base game the plan needs and whether the shared cache already has it.
    // Without the cache the plan is a preview only (BaseFetchRequired): nothing is downloaded
    // until the user accepts, and CanInstall stays false until the fetch is verified.
    string? BaseStore = null, string? BaseManifestId = null, bool BaseFetchRequired = false,
    string? BaseFetchBlockReason = null,
    // PAK-146 review: the Steam depot id the manifest above belongs to. A pair is a pin; a build
    // id is never one, and a store that pins by build id has no depot.
    string? BaseDepotId = null)
{
    // Nothing is installed from a preview and nothing from an unverified base: the first consent
    // only fetches, and the full plan that follows is a second question.
    public bool CanInstall => BlockReason is null && !BaseFetchRequired
        && (Preparations.Count > 0 || SourcePlan?.CanInstall == true || ReadyForExecution);
    // The preview is runnable only as "fetch exactly this build": a pinned depot+manifest pair,
    // or Epic's manifest file.
    public bool CanFetch => BlockReason is null && BaseFetchRequired && BaseFetchBlockReason is null
        && BaseDepotId is not null && BaseManifestId is not null;
    public IReadOnlyList<string> Warnings => WarningCodes ?? [];
}

// What accepting a plan did. One call never does both: Fetched means only the base went into the
// shared cache and the full plan came back; Installed means the plan's writes were applied.
public enum ModpackInstallStage { None, Fetched, Installed }

public sealed record ModpackInstallResult(bool Success, string ProfileId, string? Error,
    ModpackInstallStage Stage = ModpackInstallStage.None, ModpackInstallPlan? Plan = null);

public interface IModpackInstallService
{
    Task<ModpackInstallPlan> PrepareAsync(GameCatalogItem game, ModpackDefinition pack, CancellationToken cancellationToken = default);
    Task<ModpackInstallResult> InstallAsync(GameCatalogItem game, ModpackDefinition pack,
        ModpackInstallPlan plan, IProgress<double>? progress = null, CancellationToken cancellationToken = default);
}

// Adapts catalog entries to the existing Thunderstore and transactional Core installers.
//
// PAK-146 D: a normal install never writes into the user's game. The plan first proves the
// installation is one exact cached vanilla build; the mods then go into a separate tree
// prepared from that read-only cache (PackageMaterializer), and only a fully successful run
// registers the package. Two packs on the same base get two trees, and vanilla and the cache
// are never touched. Without a verified base the install is refused instead of guessed.
public sealed class ModpackInstallService : IModpackInstallService
{
    private readonly string appDataRoot;
    private readonly ModpackSourceInstaller sourceInstaller;
    private readonly ICatalogTransport? catalogTransport;
    private readonly IPackageTransport? packageTransport;
    private readonly GitHubReleaseService? githubService;
    private readonly SteamCredentialStore steamCredentials;
    private readonly Func<DepotPrompt, CancellationToken, Task<string>>? steamPrompt;
    // PAK-154: legendary signs in with the user's Epic account to fetch a pinned Epic manifest.
    private readonly Func<CancellationToken, Task<LegendaryTokens>>? epicTokens;

    public ModpackInstallService() : this(DefaultAppDataRoot()) { }

    internal ModpackInstallService(string appDataRoot, ModpackSourceInstaller? sourceInstaller = null,
        ICatalogTransport? catalogTransport = null, IPackageTransport? packageTransport = null,
        GitHubReleaseService? githubService = null, SteamCredentialStore? steamCredentials = null,
        Func<DepotPrompt, CancellationToken, Task<string>>? steamPrompt = null,
        Func<CancellationToken, Task<LegendaryTokens>>? epicTokens = null)
    {
        // The app's own data signs legendary in with the user's Epic account (as Steam uses its stored
        // sign-in); a test's own root gets no account unless it passes one.
        this.epicTokens = epicTokens ?? (Phaket.Core.AppPaths.IsDefaultRoot(appDataRoot)
            ? LegendaryTokenProvider.From(new Phaket.Core.Accounts.EpicAccountService()) : null);
        this.appDataRoot = Path.GetFullPath(appDataRoot);
        this.sourceInstaller = sourceInstaller ?? new ModpackSourceInstaller(packageTransport);
        this.catalogTransport = catalogTransport;
        this.packageTransport = packageTransport;
        this.githubService = githubService;
        this.steamCredentials = steamCredentials ?? new SteamCredentialStore();
        this.steamPrompt = steamPrompt;
    }

    // PAK-105: the catalog installer is built on the install worker. A test needs to see
    // the Steam prompt and credential store that actually reach it (and may swap the
    // base-game source), so construction goes through this seam.
    internal Func<ModCatalogClient, ProfileStore, SteamCredentialStore,
        Func<DepotPrompt, CancellationToken, Task<string>>, ModInstallService>? InstallServiceFactory;

    // PAK-146 D: the shared vanilla cache. The game page materializes a package from this same
    // root, so a prepared package tree and a launched one are the same tree. The default app data
    // (no root was given) uses the user's cache; any other root — a test's temp app data — keeps
    // its cache beside it and never reads the user's.
    internal string CacheRoot => SamePath(appDataRoot, DefaultAppDataRoot())
        ? Phaket.Core.AppPaths.VanillaCache
        : Path.Combine(appDataRoot, "vanilla-cache");

    // PAK-146/158: where earlier builds kept the cache (beside the app data, then under
    // LocalApplicationData/Phaket). Those entries are still verified bases; they are READ where
    // they are found and never copied or deleted, so nothing already fetched is fetched again.
    internal IReadOnlyList<string> LegacyCacheRoots => SamePath(appDataRoot, DefaultAppDataRoot())
        ? Phaket.Core.AppPaths.LegacyVanillaCaches.Where(root => !SamePath(root, CacheRoot)).ToArray()
        : [];

    // Entry directories to read for one game+store+version, canonical first. A new fetch always
    // goes to CacheRoot; this list is lookup only.
    internal IReadOnlyList<string> CacheDirectories(string game, string store, string version) =>
        new[] { CacheRoot }.Concat(LegacyCacheRoots).Select(root => CacheEntryDirectory(root, game, store, version))
            .Distinct(OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal).ToArray();

    private static string DefaultAppDataRoot() => Phaket.Core.AppPaths.Config;

    // Test seam: a fixture provisioned into the cache instead of DepotDownloader.
    internal IBaseGameSource? BaseGameSourceOverride { get; set; }


    // The package tree the game page materializes and launches from (same layout).
    internal static string PackageRoot(string appDataRoot, string gameSlug, string packageId) =>
        PathBoundary.Resolve(Path.Combine(Phaket.Core.AppPaths.PackagesFor(appDataRoot), gameSlug), SafePackageKey(packageId));

    // PAK-146 D: the executor's ledger, backups and journals for one package. Kept outside the
    // package tree: inside it they would become content of the copy the game page materializes.
    internal static string PackageStateRoot(string appDataRoot, string gameSlug, string packageId) =>
        PathBoundary.Resolve(Path.Combine(Phaket.Core.AppPaths.PackagesFor(appDataRoot), gameSlug),
            SafePackageKey(packageId) + ".state");

    private static string SafePackageKey(string value) =>
        value.Length > 0 && char.IsAsciiLetterOrDigit(value[0])
            && value.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_' or '.')
            ? value
            : Convert.ToHexStringLower(SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(value)))[..24];

    // A folder name this app derives from a package id: what SafePackageKey answers for some id.
    private static bool IsPackageKey(string value) => SamePath(SafePackageKey(value), value);

    // PAK-146 D: the id a plan names its tree by. One per prepared package; a fixture pins it
    // through this seam to reproduce an occupied target.
    internal Func<string> NewPackageId { get; set; } = () => Guid.NewGuid().ToString("N");

    public async Task<ModpackInstallPlan> PrepareAsync(GameCatalogItem game, ModpackDefinition pack,
        CancellationToken cancellationToken = default)
    {
        var enabledItems = pack.Items.Where(item => item.Enabled).ToArray();
        if (enabledItems.Length == 0) return Block("Catalog.InstallEmpty");
        var selected = game.SelectedInstallation;
        if (selected is null || !Directory.Exists(selected.RootPath)) return Block("Catalog.InstallGameMissing");
        if (!string.Equals(game.Definition.Slug, pack.GameId, StringComparison.OrdinalIgnoreCase))
            return Block("Catalog.InstallGameMismatch");

        string profileBase = Path.Combine(appDataRoot, "modpack-profiles", Guid.NewGuid().ToString("N"));
        string profileId = Guid.NewGuid().ToString("N");
        string packagesRoot = Path.Combine(appDataRoot, "packages", "modpacks", profileId);
        string stagingRoot = Path.Combine(appDataRoot, "staging", "modpacks", profileId);
        string installerProfileRoot = Path.Combine(profileBase, "sources");
        string vanillaRoot = Path.GetFullPath(selected.RootPath);
        var warnings = new List<string>();
        var preparations = new List<InstallPreparation>();
        ModpackSourceInstallPlan? sourcePlan = null;
        ModpackSourceInstallContext? sourceContext = null;
        // PAK-146: everything the user decides on before the first write — what will run and what
        // it needs from the base game. A preview carries these even when it cannot run yet.
        var steps = new List<string> { "Catalog.PlanCheck", "Catalog.PlanDownload", "Catalog.PlanRestore", "Catalog.PlanPrepare" };
        string packageId = "";
        string packageRoot = "";
        string packageState = "";
        // Only a verified cached build becomes a package: the installation's own appmanifest facts
        // name its version. The preview names that exact version and manifest even when the cache
        // is still missing, so accepting it fetches one build, never "latest".
        var installed = InstalledVersionFor(pack.GameId, selected);
        if (installed is null) return Block("Catalog.InstallBaseUnverified");
        // PAK-154: a pack pinned to its author's build installs only onto that build. Another
        // build is said plainly instead of silently building the pack on the user's own one.
        // A build this installation cannot name is the same refusal: a ready cache is not proof
        // of the pin, so a pinned pack never plans on an unverified base (fail closed).
        if (pack.Game is { } pinned)
        {
            if (GamePinOf(pack.GameId, selected, appDataRoot) is not { } own)
                return Block("Catalog.InstallBaseUnverified");
            if (!pinned.SameBuild(own))
                return Block("Catalog.InstallBuildMismatch");
        }
        // A cached base continues into the full plan below (it re-verifies the entry against this
        // installation's build first); a missing one is a preview whose acceptance fetches it.
        packageId = NewPackageId();
        packageRoot = PackageRoot(appDataRoot, pack.GameId, packageId);
        packageState = PackageStateRoot(appDataRoot, pack.GameId, packageId);
        if (!PackageTargetFree(packageRoot, packageState)) return Block("Catalog.InstallTargetExists");
        var cached = CacheEntry(pack.GameId, selected.Store, installed);
        if (cached is null)
        {
            // Nothing is fetched and nothing is planned against a tree that does not exist; the host
            // asks, then InstallAsync provisions this exact build and plans against the verified
            // result. A store that cannot be fetched has a readable reason instead of a silent dead end.
            return PreparePreview(game, pack, vanillaRoot, packageId, packageRoot, packageState,
                selected, installed);
        }
        string cacheDirectory;
        string baseVersion;
        FetchPin? fetchPin = null;
        try
        {
            var facts = PackageFacts(game, selected, out var verified);
            if (facts is null) return Block("Catalog.InstallBaseUnverified");
            (cacheDirectory, baseVersion) = (verified!.CacheDirectory, facts.GameVersion!);
            fetchPin = PinOf(selected, installed);
            // The installation only proves the base; the read-only cache is where the plan is
            // computed (the tree is identical), and the install writes its own package tree.
            var installTarget = new InstallTarget(verified.CacheDirectory, selected.Store, false);
            warnings.Add("PACKAGE_SEPARATE_TREE");
            // PAK-154: a public pack that names no author build (published before the pin, or from
            // a store whose build Phaket cannot read, e.g. Epic) is built on the user's own one: said.
            if (pack.IsPublic && pack.Game is null) warnings.Add("Catalog.InstallUnpinnedBuild");
            // PAK-146 D: only an exact cached build becomes a package. The installation must be
            // the cached build, not merely report it: an in-place mod or an edited game file
            // would otherwise be copied into the package as "vanilla". Checked before the mods
            // are planned, so a user's own missing archive keeps its readable hint.
            if (!PackageMaterializer.Matches(vanillaRoot, verified.CacheDirectory, cancellationToken,
                    game.Definition.WritableAreas, buildId: installed.BuildId,
                    store: verified.Marker.Store, version: verified.Marker.Version, manifestId: verified.Marker.ManifestId))
                return Block("Catalog.InstallBaseUnverified");

            // SusModder compositions go through the same catalog pipeline as Thunderstore
            // (PAK-105): the server stores name/version only, so the mod is resolved from
            // the synced catalog by full name or, for SusModder, by its external id.
            var catalogItems = enabledItems.Where(item => item.Source is "thunderstore" or "susmodder").ToArray();
            if (catalogItems.Length > 0)
            {
                var endpoint = CatalogSettings.Load(CatalogSettings.SettingsFile(appDataRoot));
                using var http = new HttpClient { BaseAddress = new Uri(endpoint), Timeout = TimeSpan.FromSeconds(15) };
                using var db = new ModCatalogStore(ModCatalogStore.PathForEndpoint(appDataRoot, new Uri(endpoint)));
                var client = new ModCatalogClient(catalogTransport ?? new HttpCatalogTransport(http), db);
                await client.SyncAsync(pack.GameId, cancellationToken);
                var mods = db.GetMods(pack.GameId);
                var byId = mods.ToDictionary(mod => mod.Id, StringComparer.OrdinalIgnoreCase);
                // A Thunderstore package may share the SusModder namespace/name, so a
                // SusModder item only ever resolves inside the SusModder catalog rows.
                var susModder = mods.Where(mod => string.Equals(mod.Source, "susmodder", StringComparison.OrdinalIgnoreCase)).ToArray();
                // PAK-97: every SusModder item is resolved to its catalog row first, so the
                // plan's full×dll pairs are known before any package is downloaded. NW blocks
                // the plan, NT becomes a plan warning; one signal of each kind suffices.
                var resolved = catalogItems.Select(item => (Item: item, Found: item.Source == "susmodder"
                    ? item.ModId is { Length: > 0 } externalId
                        ? susModder.FirstOrDefault(mod => string.Equals(mod.ExternalId, externalId, StringComparison.Ordinal))
                        : susModder.FirstOrDefault(mod => string.Equals(mod.FullName, item.Name, StringComparison.OrdinalIgnoreCase))
                    : item.ModId is not null && byId.TryGetValue(item.ModId, out var byIdFound) ? byIdFound : null)).ToArray();
                var planItems = resolved
                    .Where(pair => pair.Found is { Packaging: "full" or "dll" } && !string.IsNullOrWhiteSpace(pair.Found.ExternalId))
                    .Select(pair => (Id: pair.Found!.ExternalId!, Name: pair.Found.FullName, Packaging: pair.Found.Packaging!)).ToArray();
                var findings = ModCompatibilityResolver.Check(db.GetCompatibility(pack.GameId), planItems);
                if (findings.FirstOrDefault(item => item.Signal == ModCompatibilitySignal.Block) is { } blocked)
                    throw new PhaketException(ErrorCodes.ModCompatibilityBlocked, ("full", blocked.FullName), ("dll", blocked.DllName));
                if (findings.FirstOrDefault(item => item.Signal == ModCompatibilitySignal.Warn) is { } untested)
                    warnings.Add($"MOD_COMPATIBILITY_UNTESTED|{untested.FullName}|{untested.DllName}");
                var install = new ModInstallService(appDataRoot, client, packageTransport ?? new HttpPackageTransport(),
                    catalogTransport: catalogTransport, vanillaCacheRoot: CacheRoot);
                for (int i = 0; i < catalogItems.Length; i++)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    var item = catalogItems[i];
                    var found = resolved[i].Found;
                    if (found is null)
                        return Block(item.Source == "susmodder" ? "Catalog.InstallSusModderUnavailable" : "Catalog.InstallPlanFailed");
                    var preparation = await install.PrepareAsync(pack.GameId, found.FullName, item.Version,
                        endpoint, installTarget, ct: cancellationToken,
                        profileRootOverride: Path.Combine(profileBase, item.Source, i.ToString("D4", System.Globalization.CultureInfo.InvariantCulture)),
                        modId: found.Id);
                    if (preparation.Conflicts.Count > 0) return Block("Catalog.InstallVersionConflict");
                    if (preparation.Plans.Count == 0 || preparation.Plans.Any(p => p.Operations.Count == 0))
                        return Block("Catalog.InstallPlanEmpty");
                    preparations.Add(preparation);
                    warnings.AddRange(preparation.Plans.SelectMany(plan => plan.Warnings));
                }
            }

            var sourceModItems = enabledItems.Where(item => item.Source is "github" or "nexus").ToArray();
            var sourceItems = new List<ModpackSourceItem>(sourceModItems.Length);
            if (sourceModItems.Length > 0)
            {
                using var ownedGitHub = githubService is null ? new GitHubReleaseService() : null;
                var github = githubService ?? ownedGitHub!;
                foreach (var item in sourceModItems)
                {
                    if (item.Source == "nexus")
                    {
                        // W1: a public package never brings a local archive path from the server, so the
                        // user has to point the downloaded archive themselves before a plan is made.
                        if (string.IsNullOrWhiteSpace(item.ManualPath))
                            return Block(pack.IsPublic ? "Catalog.InstallNexusLocalArchiveRequired" : "Catalog.InstallNexusManualRequiredHint");
                        if (pack.IsPublic && !NexusManualViewModel.IsValidArchive(item.ManualPath))
                            return Block("Catalog.InstallNexusLocalArchiveRequired");
                    }
                    sourceItems.Add(await ToCoreItemAsync(item, github, cancellationToken));
                }
            }

            // PAK-146 D: the package id is minted before the GitHub/Nexus plan is made, so that plan
            // and the run below use one package tree and one ledger (both names are already set).
            if (sourceItems.Count > 0)
            {
                Directory.CreateDirectory(packagesRoot);
                Directory.CreateDirectory(stagingRoot);
                Directory.CreateDirectory(profileBase);
                // The source plans are built for the package tree they will run in (both contexts
                // name that tree), so nothing is rendered into the cache and no retargeting is needed.
                sourceContext = new ModpackSourceInstallContext("install-" + profileId, profileId,
                    packageRoot, installerProfileRoot, stagingRoot, packagesRoot, packageState,
                    game.Definition, facts, VanillaCacheRoot: CacheRoot);
                sourcePlan = await sourceInstaller.PrepareAsync(sourceItems, sourceContext, cancellationToken);
                if (!sourcePlan.CanInstall) return Block("Catalog.InstallPlanEmpty");
                warnings.AddRange(sourcePlan.Warnings);
            }
        }
        catch (OperationCanceledException) { throw; }
        catch (PhaketException ex) { return Block(MapCoreError(ex.Error.Code)); }
        catch (Exception ex) when (ex is HttpRequestException or IOException or UnauthorizedAccessException or InvalidOperationException or ArgumentException)
        {
            return Block("Catalog.InstallPlanFailed");
        }

        return new(vanillaRoot, Steps(steps, preparations, sourcePlan), preparations, ReadyForExecution: true,
            SourcePlan: sourcePlan, SourceContext: sourceContext, ProfileId: profileId,
            WarningCodes: warnings.Distinct(StringComparer.Ordinal).ToArray(),
            PackageId: packageId, PackageGameRoot: packageRoot, VanillaCacheDirectory: cacheDirectory,
            BaseVersion: baseVersion, PackageStateRoot: packageState,
            BaseStore: selected.Store, BaseManifestId: fetchPin?.ManifestId,
            BaseDepotId: fetchPin?.DepotId);
    }

    // The plan's own write list, after the fixed reading/downloading steps.
    private static List<string> Steps(List<string> steps, IReadOnlyList<InstallPreparation> preparations,
        ModpackSourceInstallPlan? sourcePlan)
    {
        steps.AddRange(preparations.SelectMany(p => p.Plans.SelectMany(plan => plan.Operations))
            .Select(operation => operation.Kind + " · " + operation.TargetPath));
        if (sourcePlan is not null) steps.AddRange(sourcePlan.Items.SelectMany(item => item.Plan.Operations)
            .Select(operation => operation.Kind + " · " + operation.TargetPath));
        return steps;
    }

    // PAK-146: the plan a user sees before the cache exists. It names the exact build (version
    // and depot manifest, from the installation's own appmanifest) and every mod the pack would
    // install, and states that accepting fetches that one build. No tree is planned (there is no
    // verified base to plan against) and nothing is written; the plan is not runnable until the
    // fetch is verified (BaseFetchRequired), which happens in InstallAsync after the user accepts.
    // The depot first: the mod list is only shown when this build can be fetched at all, so a
    // preview never pretends there is something to accept.
    private static ModpackInstallPlan PreparePreview(GameCatalogItem game, ModpackDefinition pack, string vanillaRoot,
        string packageId, string packageRoot, string packageState, InstallationChoice selected,
        InstalledVersion installed)
    {
        var pin = PinOf(selected, installed);
        var fetchBlock = FetchBlockReason(selected, installed);
        // A preview that cannot be fetched is a readable refusal, not a plan: it names no tree.
        if (fetchBlock is not null)
            return new(vanillaRoot, ["Catalog.PlanCheck"], [], BlockReason: "Catalog.InstallBaseUnverified",
                BaseStore: selected.Store, BaseVersion: installed.Version, BaseFetchBlockReason: fetchBlock,
                BaseFetchRequired: true);
        var steps = new List<string>
        {
            "Catalog.PlanBaseFetch · " + string.Join(" · ",
                new[] { selected.Store, installed.Version, pin?.DepotId, pin?.ManifestId }.Where(value => !string.IsNullOrEmpty(value))),
        };
        steps.AddRange(pack.Items.Where(item => item.Enabled)
            .Select(item => "Catalog.PlanModSource · " + DescribeItem(item)));
        // BlockReason stays null: the plan IS readable, it just is not runnable yet (CanInstall).
        return new(vanillaRoot, steps, [], BlockReason: null, ReadyForExecution: false, ProfileId: null,
            PackageId: packageId, PackageGameRoot: packageRoot, PackageStateRoot: packageState,
            BaseStore: selected.Store, BaseVersion: installed.Version, BaseManifestId: pin?.ManifestId,
            BaseDepotId: pin?.DepotId, BaseFetchRequired: true, BaseFetchBlockReason: null,
            WarningCodes: pack.IsPublic && pack.Game is null ? ["Catalog.InstallUnpinnedBuild"] : null);
    }

    // The pair that pins one Steam build: the depot id and that depot's manifest id, both from
    // the installation's own appmanifest. A build id is not a manifest (DepotDownloader would
    // download the current build), so without a pair there is no pin.
    private sealed record FetchPin(string DepotId, string ManifestId);

    // PAK-146 review: a game may have several installed depots (content, language, DLC), and the
    // game's own files are the content depot's. That depot is the one this installation names in
    // the build registry, and the manifest must be exactly the one installed for it. Two
    // candidates, an unregistered depot, an unpinned depot or a build id dressed up as a manifest
    // are all "no pin": the fetch is refused instead of downloading another depot's build.
    private static FetchPin? PinOf(InstallationChoice selected, InstalledVersion installed)
    {
        // Epic pins the manifest file of the version; there is no depot.
        if (selected.Store == "epic")
            return installed.ManifestIds.FirstOrDefault() is { Length: > 0 } epicManifest ? new FetchPin("", epicManifest) : null;
        if (selected.Store != "steam" || installed.Depots is not { Count: > 0 } depots) return null;
        var named = installed.DepotIds.Distinct(StringComparer.Ordinal).ToArray();
        if (named.Length != 1) return null;
        var depot = named[0];
        if (!depots.TryGetValue(depot, out var manifest)) return null;
        return PublishedManifest(depot, manifest, installed.BuildId) is { } pinned ? new FetchPin(depot, pinned) : null;
    }

    // A manifest id is a number the store published for that depot. The build id is a number
    // too, and listing it in the registry's manifest ids does not make it one.
    private static string? PublishedManifest(string depot, string manifest, string buildId) =>
        !string.IsNullOrWhiteSpace(manifest) && manifest != buildId && depot != buildId
        && manifest.All(char.IsAsciiDigit) && depot.All(char.IsAsciiDigit) ? manifest : null;

    private static string DescribeItem(ModpackMod item) =>
        string.Join(" · ", new[] { item.Source, item.Name, item.Version }.Where(value => !string.IsNullOrEmpty(value)));

    // PAK-146: only the stores with an official fetch tool (DepotDownloader for Steam, legendary
    // for Epic) can be fetched; any other store is refused in readable words instead of a silent
    // dead end. The build is always pinned to one exact build: Steam by its depot+manifest pair,
    // Epic by its manifest file. Never "latest", never a build id: a store that cannot name one
    // exact build is refused.
    private static string? FetchBlockReason(InstallationChoice selected, InstalledVersion installed) =>
        selected.Store switch
        {
            "steam" when PinOf(selected, installed) is not null => null,
            "epic" when !string.IsNullOrWhiteSpace(installed.ManifestIds.FirstOrDefault()) => null,
            _ => "Catalog.InstallBaseUnverified",
        };

    // PAK-146 D: a package is only a package on the base it was verified against. The
    // installation and the cache are only read here (the cache's recorded hash is the
    // executor's trust anchor), so this check changes neither.
    public async Task<ModpackInstallResult> InstallAsync(GameCatalogItem game, ModpackDefinition pack,
        ModpackInstallPlan plan, IProgress<double>? progress = null, CancellationToken cancellationToken = default)
    {
        // PAK-146 review: accepting a preview is the consent to FETCH the base only. This call
        // returns the full plan made against the verified cache, and the user consents to that
        // plan separately: one action never both downloads a build and writes a package.
        if (plan.BaseFetchRequired)
            return await ProvisionBaseAsync(game, pack, plan, cancellationToken, progress);
        // A plan this build can only carry out by preparing a package (the tree it names proves
        // that) is answered with that reason even when its own mods blocked the prepare: the page
        // uses the plan's reason to tell a refusal taken before any read (no block) from one that
        // came after reading (its own words).
        if (plan.PackageGameRoot is not null && plan.VanillaCacheDirectory is not null && !plan.CanInstall)
            return new(false, plan.ProfileId ?? "", plan.BlockReason ?? "Catalog.InstallPlanFailed");
        if (!plan.CanInstall || plan.ProfileId is null) return new(false, "", plan.BlockReason ?? "Catalog.InstallPlanFailed");
        if (plan.PackageGameRoot is null || plan.VanillaCacheDirectory is null || plan.PackageId is null
            || plan.PackageStateRoot is null
            || game.SelectedInstallation is not { } selected
            || InstalledVersionFor(pack.GameId, selected) is not { } installed
            || installed.Version != plan.BaseVersion
            // The cache is the executor's trust anchor: it must still be this exact build's tree,
            // or a materializer would copy a base the plan never verified. The entry must be one
            // this installation names (canonical, or the earlier location it was read from), and
            // its marker must still name this store/version and the pin the plan showed.
            || !CacheDirectories(pack.GameId, selected.Store, installed.Version)
                .Any(directory => SamePath(plan.VanillaCacheDirectory, directory))
            || !BaseStillVerified(plan.VanillaCacheDirectory, selected, installed))
            return new(false, plan.ProfileId, "Catalog.InstallBaseUnverified");
        // PAK-146 fail-closed: no recipe of this plan may reach the executor with a game.provision
        // that the verified entry does not already answer. Refused here, before the tree and any
        // ledger exist, whatever the returned plan object says.
        if (!ProvisionIsCached(plan.VanillaCacheDirectory, pack.GameId, plan.Preparations.SelectMany(preparation => preparation.Plans)
                .Concat(plan.SourcePlan?.Items.Select(item => item.Plan) ?? [])))
            return new(false, plan.ProfileId, "Catalog.InstallBaseFetchUnavailable");
        // PAK-105: a full package may provision its vanilla through DepotDownloader, which
        // asks for a Steam Guard code or a mobile confirmation. The dialog lives on the UI
        // thread, so the context is captured before the worker starts (as in the catalog
        // install); the shared view model keeps the same dialog as the library install.
        var ui = SynchronizationContext.Current;
        var prompt = steamPrompt ?? ((p, ct) => SteamPromptViewModel.Shared.RequestAsync(p, ct, ui));
        // The mobile notice has no answer; it opens on the tool's output line and closes
        // when the run ends. The sink is created here so Progress is marshalled to the UI.
        var mobile = SteamPromptViewModel.MobileConfirmationSink();
        var profileId = plan.ProfileId;
        // The executor is synchronous and can wait on the user, so it must not run on the UI thread.
        return await Task.Run(() => InstallCoreAsync(game, pack, plan, profileId, prompt, mobile, progress, cancellationToken), cancellationToken);
    }

    // PAK-146: accepting a preview fetches the ONE pinned build it named into the shared vanilla
    // cache (official tooling only: DepotDownloader for Steam), never into the game folder. The
    // fetch fills a staging tree under the key's lock; publication is a no-replace rename, so an
    // entry that exists by then is kept byte-identical and this fetch is dropped. The verified
    // entry is then planned against like any cached base: the full plan is a separate consent.
    private async Task<ModpackInstallResult> ProvisionBaseAsync(GameCatalogItem game, ModpackDefinition pack,
        ModpackInstallPlan preview, CancellationToken cancellationToken, IProgress<double>? progress = null)
    {
        cancellationToken.ThrowIfCancellationRequested();
        // The preview must still be *this* installation's one pinned build.
        if (!preview.BaseFetchRequired || game.SelectedInstallation is not { } selected
            || preview.BaseStore != selected.Store
            || InstalledVersionFor(pack.GameId, selected) is not { } installed
            || installed.Version != preview.BaseVersion
            || PinOf(selected, installed) is not { } pin
            || pin.ManifestId != preview.BaseManifestId || pin.DepotId != preview.BaseDepotId)
            return new(false, "", "Catalog.InstallBaseUnverified", ModpackInstallStage.None);
        var store = selected.Store;
        var version = installed.Version;
        var ui = SynchronizationContext.Current;
        var prompt = steamPrompt ?? ((p, ct) => SteamPromptViewModel.Shared.RequestAsync(p, ct, ui));
        var source = BaseGameSourceOverride ?? new ToolBaseGameSource(steamCredentials: steamCredentials,
            steamPrompt: prompt, mobileConfirmation: SteamPromptViewModel.MobileConfirmationSink(),
            steamAppId: game.Definition.StoreIds?.GetValueOrDefault("steam"), steamDepotId: game.Definition.StoreDepots?.GetValueOrDefault("steam"), epicAppId: game.Definition.StoreIds?.GetValueOrDefault("epic"), epicManifestMirror: game.Definition.EpicManifestMirror,
            epicTokens: epicTokens, epicManifestHashes: pack.Game?.ManifestHashes,
            // The fetch fills the first half of the bar ("downloading"); checking and the package follow.
            progress: progress is null ? null : new Progress<double>(share => progress.Report(share * 0.5)));
        var failure = await Task.Run(async () =>
        {
            var cacheDir = VanillaCache.DirectoryFor(CacheRoot, pack.GameId, store, version);
            using var gate = VanillaCache.Lock(VanillaCache.LockPath(CacheRoot, pack.GameId, store, version));
            // Another run may have fetched it while this one waited for the lock.
            if (CacheEntry(pack.GameId, store, installed) is not null) return null;
            var staging = VanillaCache.StagingDirectoryFor(CacheRoot, pack.GameId, store, version);
            try
            {
                Directory.CreateDirectory(staging);
                var prepared = await source.TryPrepareAsync(store, version, pin.ManifestId, staging, cancellationToken, pin.DepotId);
                if (!prepared.Success) return prepared.ErrorCode ?? "Catalog.InstallBaseFetchFailed";
                game.Definition.MarkNativeExecutable(staging, OperatingSystem.IsWindows() ? "windows" : "linux");
                VanillaCache.WriteMarker(staging, new VanillaCacheMarker(store, version, pin.ManifestId, "host-runner", DateTimeOffset.UtcNow));
                // Only a fetch that is exactly this installation's build is published: an incomplete
                // or different tree would otherwise be trusted as "the cached base" from now on.
                if (!PackageMaterializer.Matches(selected.RootPath, staging, cancellationToken, game.Definition.WritableAreas,
                        buildId: installed.BuildId, store: store, version: version, manifestId: pin.ManifestId))
                    return "Catalog.InstallBaseUnverified";
                if (!VanillaCachePublish.TryPublish(staging, cacheDir, CacheRoot)) return "Catalog.InstallBaseUnverified";
                return null;
            }
            finally
            {
                if (Directory.Exists(staging) && new DirectoryInfo(staging).LinkTarget is null)
                    Directory.Delete(staging, recursive: true);
            }
        }, cancellationToken);
        if (failure is not null) return new(false, "", failure, ModpackInstallStage.None);
        // The verified entry answers now: the full plan over it is the next question.
        var plan = await PrepareAsync(game, pack, cancellationToken);
        return new(plan.CanInstall || plan.BlockReason is null, plan.ProfileId ?? "", plan.BlockReason,
            ModpackInstallStage.Fetched, plan);
    }

    private async Task<ModpackInstallResult> InstallCoreAsync(GameCatalogItem game, ModpackDefinition pack,
        ModpackInstallPlan plan, string profileId, Func<DepotPrompt, CancellationToken, Task<string>> prompt,
        IProgress<string?> mobile, IProgress<double>? progress, CancellationToken cancellationToken)
    {
        var profiles = new ProfileStore(appDataRoot);
        var profileData = profiles.For(pack.GameId);
        var previousProfile = profileData.ActiveProfileId;
        // The package tree is the whole installation: everything the plan executes goes there.
        string root = plan.PackageGameRoot!;

        // PAK-146 D: the executor's ledger, backups and journals are not game files, so they live
        // outside the package tree; otherwise they would become content of the copy the game page
        // materializes on launch, and re-materializing after an uninstall would wipe them.
        string stateRoot = PackageStateRoot(appDataRoot, pack.GameId, plan.PackageId!);
        // PAK-146 D: a plan only ever writes the tree it names, and never over one that already
        // exists. The tree is re-derived from the package id, so a plan whose target was swapped
        // (or whose state root is elsewhere) is refused here, before any mutation.
        string expectedRoot, expectedState;
        try
        {
            expectedRoot = PackageRoot(appDataRoot, pack.GameId, plan.PackageId!);
            expectedState = PackageStateRoot(appDataRoot, pack.GameId, plan.PackageId!);
        }
        catch (PhaketException) { return new(false, profileId, "Catalog.InstallBaseUnverified"); }
        // The executor runs inside the package tree; inside the read-only cache it would render
        // the protected base, so the tree is materialized here, first, and nothing else runs there.
        if (!SamePath(root, expectedRoot) || !SamePath(stateRoot, expectedState)
            || plan.PackageStateRoot is not { } plannedState || !SamePath(plannedState, expectedState)
            || !PackageTargetFree(expectedRoot, expectedState)
            || !Directory.Exists(plan.VanillaCacheDirectory!)
            || !CacheIntact(plan.VanillaCacheDirectory!)
            || !ExecuteInThisTree(plan, root))
            return new(false, profileId, "Catalog.InstallBaseUnverified");
        var registry = new InstallRegistry(Path.Combine(appDataRoot, "installs.json"));
        var registered = new List<(string RecipeId, string GameRoot, PlanExecutionContext Context)>();
        // The package tree and its state are removed by a failed run only when this run itself put
        // the tree there: the name was free, the materializer promoted it with a no-replace rename,
        // and it is still a plain directory under Phaket's own packages folder (see RemoveOwnTree).
        bool materialized = false;
        // The rules a pack only ever gains through a package: without them the recipe engine
        // refuses writes into a modloader folder an in-place install created.
        var definition = WithPackageWritableAreas(game.Definition);
        try
        {
            profiles.CreateBackup(pack.GameId, $"{pack.Name} · przed instalacją", "modpack-restore-point");
            // The base tree first: only then does anything run against it. The tree is NOT created
            // here: the materializer builds its own staging tree and publishes it, so a free target
            // is expected and a directory this run made in advance would only be one more name a
            // swapped link could turn into a foreign write.
            progress?.Report(0);
            await PackageMaterializer.MaterializeAsync(plan.VanillaCacheDirectory, root, null, cancellationToken);
            materialized = true;
            var profile = new GameProfile
            {
                Id = profileId,
                Name = pack.Name,
                Mods = plan.Preparations.SelectMany(p => p.Preview)
                    .Select(p => new ModEntry { Name = p.FullName, Version = p.Version })
                    .Concat(plan.SourcePlan?.Items.Select(item => new ModEntry { Name = item.Name, Version = item.Version }) ?? []).ToList()
            };
            profileData.Profiles.Add(profile);
            profileData.ActiveProfileId = profileId;
            profiles.Save();

            var total = plan.Preparations.Sum(p => p.Plans.Count) + (plan.SourcePlan?.Items.Count ?? 0);
            var completed = 0;
            if (plan.Preparations.Count > 0)
            {
                var endpoint = CatalogSettings.Load(CatalogSettings.SettingsFile(appDataRoot));
                using var http = new HttpClient { BaseAddress = new Uri(endpoint), Timeout = TimeSpan.FromSeconds(15) };
                using var db = new ModCatalogStore(ModCatalogStore.PathForEndpoint(appDataRoot, new Uri(endpoint)));
                var client = new ModCatalogClient(catalogTransport ?? new HttpCatalogTransport(http), db);
                var service = InstallServiceFactory?.Invoke(client, profiles, steamCredentials, prompt)
                    ?? new ModInstallService(appDataRoot, client, packageTransport ?? new HttpPackageTransport(), profiles: profiles,
                        steamCredentials: steamCredentials, steamPrompt: prompt, steamMobileConfirmation: mobile,
                        baseGameSource: BaseGameSourceOverride, vanillaCacheRoot: CacheRoot);
                foreach (var preparation in plan.Preparations)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    // Planned against the verified cache (identical to the installation), executed
                    // into the package tree: every operation target, its verification and its
                    // ledger state move with the root (Retarget), so no run discovers a different
                    // ledger than the plan was made for.
                    var moved = Retarget(preparation, root, stateRoot);
                    var result = await service.ExecuteAsync(moved, true,
                        new Progress<InstallProgress>(value => progress?.Report((completed + value.Fraction) / Math.Max(1, total))),
                        cancellationToken, profileId);
                    // PAK-146 D: an executor failure is rolled back by the executor; the run's own
                    // state (journal, ledger, backups) goes with the unregistered entries, so a
                    // failed run leaves no half-installed package. A tree this run never created
                    // is not deleted: no materialization, nothing to remove.
                    if (!result.Success)
                    {
                        RollbackRegistered(registered, profiles, pack.GameId, profileId, previousProfile, root);
                        throw new PhaketException(result.ErrorCode ?? "Catalog.InstallFailed");
                    }
                    foreach (var journal in result.Journals)
                    {
                        var index = moved.Plans.ToList().FindIndex(item => item.PlanId == journal.PlanId);
                        if (index < 0) continue;
                        var operationPlan = moved.Plans[index];
                        var executionContext = new PlanExecutionContext(
                            IsSandbox(moved) ? Path.Combine(moved.SandboxRoot, "game") : Path.GetFullPath(moved.Target.GameRoot),
                            moved.PlanProfileRoots is { Count: > 0 } roots ? roots[index] : moved.ProfileRoot,
                            moved.StagingRoot, moved.PackageRoots[index], definition,
                            operationPlan.RecipeRef.Id, profileId,
                            IsSandbox(moved) ? moved.StateRoot : stateRoot) with
                        {
                            // PAK-100: journal rollback reads the vanilla from the same shared cache.
                            VanillaCacheRoot = CacheRoot,
                            // PAK-142: the plan carries the installation the baseline is keyed by.
                            InstallationId = operationPlan.InstallationRef,
                            // PAK-146 review: the package provisions from the verified cache only.
                            // A tree that vanished or changed after the plan is refused by the
                            // executor itself, before the lock, the staging and any fetch.
                            ProvisionPolicy = PlanExecutionContext.CacheOnlyProvision,
                        };
                        // PAK-144: modded installations are pinned to the build they were installed on;
                        // a throwaway sandbox install is never pinned (same rule as ModInstallService).
                        registry.Add(Packaged(Pinned(new InstalledRecipe(operationPlan.RecipeRef.Id, operationPlan.RecipeRef.Version,
                            pack.GameId, moved.Target.Store, executionContext.GameRoot, executionContext.ProfileRoot,
                            executionContext.StagingRoot,
                            IsSandbox(moved) ? executionContext.StateRoot ?? moved.StateRoot : stateRoot,
                            IsSandbox(moved) ? moved.SandboxRoot : null,
                            DateTimeOffset.UtcNow, moved.ModFullName, moved.Version), moved),
                            plan.PackageId, pack.Name, plan.VanillaCacheDirectory));
                        registered.Add((operationPlan.RecipeRef.Id, executionContext.GameRoot, executionContext));
                    }
                    completed++;
                }
            }
            if (plan.SourcePlan is not null && plan.SourceContext is { } context)
            {
                // The source plan was made with this very tree as its game root, so its targets
                // are used as planned; a plan pointed anywhere else is not executed.
                if (!ExecuteInThisTree(plan, root) || !SamePath(context.GameRoot, root)
                    || !SamePath(context.StateRoot, stateRoot))
                    throw new PhaketException(ErrorCodes.PathOutOfBounds, ("path", plan.SourcePlan.Items[0].ExecutionContext.GameRoot));
                var outcome = sourceInstaller.Execute(plan.SourcePlan, true,
                    new Progress<InstallProgress>(value => progress?.Report((completed + value.Fraction) / Math.Max(1, total))), cancellationToken);
                if (!outcome.Success)
                {
                    RollbackRegistered(registered, profiles, pack.GameId, profileId, previousProfile, root);
                    throw new PhaketException(outcome.ErrorCode ?? "Catalog.InstallFailed");
                }
                var current = new InstallRegistry(Path.Combine(appDataRoot, "installs.json"));
                for (int i = 0; i < plan.SourcePlan.Items.Count; i++)
                {
                    var item = plan.SourcePlan.Items[i];
                    var itemState = item.ExecutionContext.StateRoot ?? stateRoot;
                    current.Add(Packaged(new InstalledRecipe(item.Plan.RecipeRef.Id, item.Plan.RecipeRef.Version, pack.GameId,
                        game.SelectedInstallation?.Store ?? "", item.ExecutionContext.GameRoot, item.ExecutionContext.ProfileRoot,
                        item.ExecutionContext.StagingRoot, itemState, null, DateTimeOffset.UtcNow, item.Name, item.Version),
                        plan.PackageId, pack.Name, plan.VanillaCacheDirectory));
                    registered.Add((item.Plan.RecipeRef.Id, item.ExecutionContext.GameRoot, item.ExecutionContext));
                    completed++;
                }
            }
            progress?.Report(1);
            return new(true, profileId, null, ModpackInstallStage.Installed);
        }
        catch (OperationCanceledException)
        {
            RollbackRegistered(registered, profiles, pack.GameId, profileId, previousProfile, root);
            if (materialized) RemoveOwnTree(pack.GameId, root, stateRoot);
            throw;
        }
        catch (PhaketException ex)
        {
            RollbackRegistered(registered, profiles, pack.GameId, profileId, previousProfile, root);
            if (materialized) RemoveOwnTree(pack.GameId, root, stateRoot);
            return new(false, profileId, MapCoreError(ex.Error.Code));
        }
        catch (Exception)
        {
            RollbackRegistered(registered, profiles, pack.GameId, profileId, previousProfile, root);
            if (materialized) RemoveOwnTree(pack.GameId, root, stateRoot);
            return new(false, profileId, "Catalog.InstallFailed");
        }
        finally
        {
            if (previousProfile is not null && profiles.For(pack.GameId).Profiles.Any(p => p.Id == previousProfile))
                profiles.SetActive(pack.GameId, previousProfile);
        }
    }

    // A failed run's own package tree and state: removed only while each is a plain directory (no
    // link on its path, none at its name) directly under this game's packages folder. A recursive
    // delete removes links inside, never their targets. Anything else is left as it is.
    private void RemoveOwnTree(string gameId, string root, string stateRoot)
    {
        var packages = Path.GetFullPath(Path.Combine(Phaket.Core.AppPaths.PackagesFor(appDataRoot), gameId));
        foreach (var tree in new[] { root, stateRoot })
        {
            try
            {
                var full = Path.GetFullPath(tree);
                if (!SamePath(Path.GetDirectoryName(full) ?? "", packages) || !Directory.Exists(full)) continue;
                var info = new DirectoryInfo(full);
                if (info.LinkTarget is not null || !IsPlainPath(full)) continue;
                Directory.Delete(full, recursive: true);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                System.Diagnostics.Trace.TraceError("Package tree cleanup failed: {0}", ex);
            }
        }
    }

    private static bool IsPlainPath(string path)
    {
        var current = Path.GetPathRoot(path) ?? "";
        foreach (var segment in path[current.Length..].Split(Path.DirectorySeparatorChar, StringSplitOptions.RemoveEmptyEntries))
        {
            current = Path.Combine(current, segment);
            if (Path.Exists(current) && new DirectoryInfo(current).LinkTarget is not null) return false;
        }
        return true;
    }

    // PAK-146 review: the rollback's own proof. Test sets it; production passes nothing.
    internal Action<string, string>? BeforeRollbackUninstall { get; set; }

    private void RollbackRegistered(List<(string RecipeId, string GameRoot, PlanExecutionContext Context)> registered,
        ProfileStore profiles, string gameId, string profileId, string? previousProfile, string packageRoot)
    {
        var registry = new InstallRegistry(Path.Combine(appDataRoot, "installs.json"));
        foreach (var entry in registered.AsEnumerable().Reverse())
        {
            try
            {
                BeforeRollbackUninstall?.Invoke(entry.RecipeId, entry.GameRoot);
                // PAK-146 review: a recipe is only executed once the package tree exists, so a
                // registered entry means this run materialized its base into that tree. Without
                // the tree nothing of this run can be in the game (the executor refuses a missing
                // root before its lock), so no stale ledger is uninstalled over whatever is at
                // that path now. Genuine installs keep the uninstall.
                if (NothingExecuted(packageRoot)) continue;
                new PlanExecutor(entry.Context).Uninstall(entry.RecipeId, DivergencePolicy.Skip);
                registry.Remove(entry.RecipeId, entry.GameRoot);
            }
            catch (Exception rollbackError) { System.Diagnostics.Trace.TraceError("Modpack rollback failed: {0}", rollbackError); }
        }
        var data = profiles.For(gameId);
        data.Profiles.RemoveAll(item => item.Id == profileId);
        data.ActiveProfileId = previousProfile;
        try { profiles.Save(); }
        catch (Exception rollbackError) { System.Diagnostics.Trace.TraceError("Modpack profile rollback failed: {0}", rollbackError); }
        // PAK-146 review: nothing here deletes a tree. Ownership of a name cannot be proven by a
        // path check, a marker, a GUID or a re-validation, and a recursive delete follows a link
        // swapped in after any of them - so with materialization disabled (the only state this
        // build has) there is no tree of ours to remove either. A tree a failed run may have left
        // is kept and named: the next prepare refuses an occupied name instead of adopting it.
        // shortcut: no cleanup until a handle-based delete lands; then remove only the tree a
        // materialization created, opened by handle, never by name.
    }

    // The package tree is the only place the executor writes in a package, so a run that never
    // built it writes nothing at all. Decided by the tree, not by which check answered first.
    private static bool NothingExecuted(string packageRoot) => !TreeIsPlainDirectory(packageRoot);

    // The rollback's proof seam: a test reaches RollbackRegistered without a materialized run.
    internal void RollbackForTest(IReadOnlyList<(string RecipeId, string GameRoot, PlanExecutionContext Context)> registered,
        ProfileStore profiles, string profileId) =>
        RollbackRegistered([.. registered], profiles, registered[0].Context.GameRoot, profileId, null,
            registered[0].GameRoot);

    // True only for a real directory at this exact path: a link or a missing name is not the tree
    // this run would have written, so a rollback never uninstalls "through" it.
    private static bool TreeIsPlainDirectory(string path) =>
        Directory.Exists(path) && new DirectoryInfo(path).LinkTarget is null;

    // PAK-146 D: a package writes only into a root that does not exist yet. A directory, file or
    // link at either target means something is already there, and it is left untouched.
    internal static bool PackageTargetFree(string packageRoot, string stateRoot) =>
        IsClear(packageRoot) && IsClear(stateRoot)
        // Any entry at the partial name counts, a link too (on Windows a file link to a directory
        // is not a Directory.Exists hit).
        && IsClear(packageRoot + PackageMaterializer.PartialSuffix);

    private static bool IsClear(string path) =>
        !Directory.Exists(path) && !File.Exists(path) && new FileInfo(path).LinkTarget is null;

    // PAK-144: modded installations are pinned to the build they were installed on;
    // a throwaway sandbox install is never pinned.
    private static bool IsSandbox(InstallPreparation preparation) =>
        preparation.Target.Sandbox || !string.IsNullOrEmpty(preparation.SandboxRoot);

    internal static InstalledRecipe Pinned(InstalledRecipe entry, InstallPreparation preparation) =>
        entry.SandboxRoot is not null || IsSandbox(preparation) ? entry : entry with
        {
            PinnedAt = DateTimeOffset.UtcNow,
            PinnedBuildId = preparation.Manifest?.BuildId is { Length: > 0 } build ? build : null,
            PinnedManifestId = preparation.Manifest?.ManifestId is { Length: > 0 } manifest ? manifest : null,
        };

    // PAK-146 D: the registry row that makes this a package on the game page.
    private static InstalledRecipe Packaged(InstalledRecipe entry, string? packageId, string packageName, string cacheDirectory) =>
        entry with { PackageId = packageId, PackageName = packageName, VanillaCacheDirectory = cacheDirectory };

    // PAK-146 review: the depot id -> that depot's installed manifest, exactly as the
    // appmanifest lists them. Nothing downstream picks one out of a list.
    private sealed record InstalledVersion(string Version, string BuildId, string[] ManifestIds,
        IReadOnlyDictionary<string, string>? Depots, IReadOnlyList<string> DepotIds);

    // The version the installation is, from its own appmanifest only: the build id, then the
    // depot manifests actually on disk. Nothing else names a version; no version is guessed.
    // PAK-154: the build an installation is, read from its own appmanifest only (store, build id,
    // every installed depot with its manifest). This is what a published pack pins.
    // The service's own app data names the catalog (registry) and cache it reads; never a default one.
    public static ModpackGamePin? GamePinOf(string gameId, InstallationChoice? selected, string appDataRoot)
    {
        if (selected is { Store: "epic" }) return EpicPinOf(gameId, selected, appDataRoot);
        if (selected is null || selected.Store != "steam") return null;
        try
        {
            var directory = new DirectoryInfo(selected.RootPath);
            if (directory.Parent?.Name != "common" || directory.Parent.Parent is not { } steamApps) return null;
            var appId = GameDefinitions.LoadAll().FirstOrDefault(game => game.Slug == gameId)?.StoreIds?.GetValueOrDefault("steam");
            if (string.IsNullOrEmpty(appId) || !appId.All(char.IsAsciiDigit)) return null;
            var path = Path.Combine(steamApps.FullName, $"appmanifest_{appId}.acf");
            if (!File.Exists(path) || SteamAdapter.ParseAppManifest(path) is not { } manifest || manifest.InstallDir != directory.Name
                || manifest.BuildId is not { Length: > 0 } build || !build.All(char.IsAsciiDigit)
                || manifest.DepotManifests is not { Count: > 0 } depots
                || depots.Any(d => !d.Key.All(char.IsAsciiDigit) || d.Value is not { Length: > 0 } m || !m.All(char.IsAsciiDigit)))
                return null;
            return new ModpackGamePin("steam", build, depots.Select(d => new ModpackDepotPin(d.Key, d.Value)).OrderBy(d => d.Id, StringComparer.Ordinal).ToArray());
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or FormatException) { return null; }
    }

    // PAK-154: an Epic installation names its version in its own files (the definition's probe);
    // the build registry names that version's manifest, as it does for Steam builds. Only a fetched
    // tree equal to the installation is trusted.
    private static string? EpicManifestOf(string gameId, string? version, string catalogPath)
    {
        if (string.IsNullOrWhiteSpace(version) || !File.Exists(catalogPath)) return null;
        using var builds = new CatalogStore(catalogPath);
        return GameBuildRegistry.ForLabel(builds.GetBuilds(gameId, "epic"), "epic", version)?.ManifestIds.FirstOrDefault(m => m.Length > 0);
    }

    private static ModpackGamePin? EpicPinOf(string gameId, InstallationChoice selected, string appDataRoot)
    {
        var definition = GameDefinitions.LoadAll().FirstOrDefault(game => game.Slug == gameId);
        var root = appDataRoot;
        string? manifest;
        try { manifest = EpicManifestOf(gameId, definition?.ProbeVersion(selected.RootPath), Path.Combine(root, "catalog.db")); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or Microsoft.Data.Sqlite.SqliteException) { return null; }
        if (manifest is null) return null;
        // The manifest this client fetched and verified for that version, when it is in the cache.
        string[]? hashes = null;
        var path = Path.Combine(new ModpackInstallService(root).CacheRoot, gameId, "epic", "manifests", manifest);
        try { if (File.Exists(path)) hashes = [Convert.ToHexStringLower(SHA256.HashData(File.ReadAllBytes(path)))]; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        return new ModpackGamePin("epic", "", [], [manifest], hashes);
    }

    private InstalledVersion? InstalledVersionFor(string gameId, InstallationChoice selected)
    {
        if (selected.Store == "epic")
        {
            var definition = GameDefinitions.LoadAll().FirstOrDefault(game => game.Slug == gameId);
            var version = definition?.ProbeVersion(selected.RootPath);
            try
            {
                return EpicManifestOf(gameId, version, Path.Combine(appDataRoot, "catalog.db")) is { } manifest
                    ? new(version!, "", [manifest], null, []) : null;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or Microsoft.Data.Sqlite.SqliteException) { return null; }
        }
        if (selected.Store != "steam") return null;
        try
        {
            var directory = new DirectoryInfo(selected.RootPath);
            if (directory.Parent?.Name != "common" || directory.Parent.Parent is not { } steamApps) return null;
            var appId = GameDefinitions.LoadAll().FirstOrDefault(game => game.Slug == gameId)?.StoreIds?.GetValueOrDefault("steam");
            if (string.IsNullOrEmpty(appId) || !appId.All(char.IsAsciiDigit)) return null;
            var path = Path.Combine(steamApps.FullName, $"appmanifest_{appId}.acf");
            if (!File.Exists(path)
                || SteamAdapter.ParseAppManifest(path) is not { } manifest
                || manifest.InstallDir != directory.Name
                || string.IsNullOrWhiteSpace(manifest.BuildId))
                return null;
            // Every installed depot counts, unpinned ones included: one entry with no manifest is still
            // a second depot, and it makes the pin fail closed instead of being skipped.
            var depots = manifest.DepotManifests is { Count: > 0 } found
                ? new Dictionary<string, string>(found, StringComparer.Ordinal) : null;
            var manifests = depots is null ? [] : depots.Values.Distinct(StringComparer.Ordinal).ToArray();
            var buildId = long.TryParse(manifest.BuildId, System.Globalization.NumberStyles.None,
                System.Globalization.CultureInfo.InvariantCulture, out var build) ? build : (long?)null;
            using var builds = new CatalogStore(Path.Combine(appDataRoot, "catalog.db"));
            var known = builds.GetBuilds(gameId, selected.Store);
            // The registry only labels the build; the label is the key the shared cache uses.
            // Its depot list is the only thing that says which of several installed depots the
            // game's own files are in, so an unlabelled installation has none.
            var registered = GameBuildRegistry.VersionForBuildId(known, selected.Store, buildId) is { } labelled
                ? GameBuildRegistry.ForLabel(known, selected.Store, labelled)
                : null;
            var version = GameBuildRegistry.VersionForBuildId(known, selected.Store, buildId)
                ?? GameBuildRegistry.VersionForManifests(known, selected.Store, manifests);
            // A build the registry has not labelled yet (it often only knows patch-note dates) is still
            // one exact build when the appmanifest names a single installed depot: its build id labels
            // the cache and its depot+manifest pin the fetch. Several depots stay unlabelled (fail closed).
            if (version is null && buildId is not null && depots is { Count: 1 })
                return new("build-" + manifest.BuildId, manifest.BuildId, manifests, depots, [.. depots.Keys]);
            // One installed depot is the game's own depot even when the registry lists none.
            return version is null ? null
                : new(version, manifest.BuildId, manifests, depots,
                    registered?.DepotIds ?? (depots is { Count: 1 } ? [.. depots.Keys] : []));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or FormatException
            or Microsoft.Data.Sqlite.SqliteException or PhaketException)
        {
            return null;
        }
    }

    // The verified cache entry for the installation's exact build: a marker for this
    // store/version and the recorded tree hash of the tree on disk.
    // PAK-146 D: this path only READS the cache. A missing entry is not fetched here: preparation
    // never starts a lock, a staging directory, a provider or a Steam prompt (a fetch needs the
    // Steam dialog and the user's consent, and belongs to InstallAsync). A missing entry is
    // reported as null, and the caller answers with a preview naming the exact build.
    private VanillaCacheFacts? CacheEntry(string gameId, string store, InstalledVersion installed)
    {
        try
        {
            // The canonical entry first; an entry the user fetched before the cache was unified
            // is read where it is, never moved. A read needs no lock: only a promotion writes.
            foreach (var cacheDirectory in CacheDirectories(gameId, store, installed.Version))
            {
                // PAK-146 fail-closed: an existing entry is trusted only when its path is safe.
                // A symlinked entry, or one resolving outside the cache root it claims to live in,
                // would make a later materializer copy (and a package write) follow the link out of
                // the cache. Such an entry is refused here, so the preview is a refusal and no write
                // of ours ever reaches the foreign target.
                if (!SafeCacheEntry(cacheDirectory, CacheRoot, LegacyCacheRoots, gameId, store, installed.Version))
                    continue;
                if (VanillaTree.Verify(cacheDirectory, store, installed.Version, installed.ManifestIds.FirstOrDefault()) is not { } hash)
                    continue;
                return VanillaCache.ReadMarker(cacheDirectory) is { } marker
                    ? new VanillaCacheFacts(marker, hash, cacheDirectory)
                    : null;
            }
            return null;
        }
        catch (Exception ex) when (ex is PhaketException or IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            return null;
        }
    }

    // PAK-146 fail-closed: the entry directory itself must not be a link, and the resolved path
    // must still sit inside the cache root the directory was named under (canonical or legacy).
    // No directory on the way to it is assumed safe: PathBoundary.Resolve walks every component.
    private static bool SafeCacheEntry(string cacheDirectory, string cacheRoot, IReadOnlyList<string> legacyRoots,
        string gameId, string store, string version)
    {
        try
        {
            var full = Path.GetFullPath(cacheDirectory);
            var info = new DirectoryInfo(full);
            // The entry itself is never a link: a materializer would copy through it.
            if (!info.Exists || info.LinkTarget is not null || (info.Attributes & FileAttributes.ReparsePoint) != 0)
                return false;
            foreach (var root in new[] { cacheRoot }.Concat(legacyRoots))
            {
                string expected;
                try { expected = CacheEntryDirectory(root, gameId, store, version); }
                catch (PhaketException) { continue; }
                if (!SamePath(expected, full)) continue;
                // Both the entry and its final target must live inside the root and its final
                // target: a link anywhere on the way cannot move the entry out of the cache.
                var rootFull = Path.GetFullPath(root);
                if (PathBoundary.IsWithin(rootFull, full)
                    && PathBoundary.IsWithin(ResolveLinks(rootFull), ResolveLinks(full)))
                    return true;
            }
            return false;
        }
        catch (Exception ex) when (ex is PhaketException or IOException or UnauthorizedAccessException or ArgumentException)
        {
            return false;
        }
    }

    // The final target of every existing component, or the input unchanged when no link is found.
    private static string ResolveLinks(string path)
    {
        var full = Path.GetFullPath(path);
        var root = Path.GetPathRoot(full) ?? "";
        var current = root;
        foreach (var segment in full[root.Length..].Split(Path.DirectorySeparatorChar, StringSplitOptions.RemoveEmptyEntries))
        {
            current = Path.Combine(current, segment);
            try
            {
                var target = Directory.Exists(current) ? new DirectoryInfo(current).ResolveLinkTarget(true)?.FullName
                    : File.Exists(current) ? new FileInfo(current).ResolveLinkTarget(true)?.FullName : null;
                if (target is not null) current = target;
            }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
        return current;
    }

    // Marker, hash and directory of the verified entry; the rules a package adds to the game's
    // definition (a package tree may hold a modloader folder the base does not).
    private sealed record VanillaCacheFacts(VanillaCacheMarker Marker, string Hash, string CacheDirectory);

    // PAK-100: the shared cache entry for one version is where the executor's own provision
    // promotes a fetched vanilla (VanillaCache.DirectoryFor), so both read the same tree.
    internal static string CacheEntryDirectory(string cacheRoot, string game, string store, string version) =>
        VanillaCache.DirectoryFor(cacheRoot, game, store, version);

    // The preparation was planned with the verified cache as its game root (that tree exists
    // before the package does) and executed in the package tree. The plan's targets are relative
    // to that root and the definition's writable areas are game-relative, so only the root move.
    // PAK-146 D: the move covers everything the executor reads against the plan — write targets,
    // verification targets, the conflict paths it reports back to the host, the staging root and
    // the ledger state — so no run finds a different ledger than the one it was planned for.
    private static InstallPreparation Retarget(InstallPreparation preparation, string packageRoot, string stateRoot)
    {
        var sourceGame = Path.GetFullPath(preparation.Target.GameRoot).TrimEnd(Path.DirectorySeparatorChar);
        // A plan may also write into its staging tree (a Thunderstore-style recipe extracts to
        // staging, then copies each file into the game). The run's staging is the package
        // state's own, so those paths move with it instead of being refused as out of bounds.
        var sourceStaging = Path.GetFullPath(preparation.StagingRoot).TrimEnd(Path.DirectorySeparatorChar);
        var targetStaging = Path.Combine(stateRoot, "staging");
        string Move(string path)
        {
            var full = Path.GetFullPath(path);
            // Only plans inside one of the plan's own roots are moved; nothing else ever
            // reaches a package tree.
            if (PathBoundary.IsWithin(sourceGame, full))
                return Path.Combine(packageRoot, Path.GetRelativePath(sourceGame, full));
            if (PathBoundary.IsWithin(sourceStaging, full))
                return Path.Combine(targetStaging, Path.GetRelativePath(sourceStaging, full));
            throw new PhaketException(ErrorCodes.PathOutOfBounds, ("path", path));
        }
        return preparation with
        {
            Target = preparation.Target with { GameRoot = packageRoot },
            Plans = preparation.Plans.Select(plan => plan with
            {
                Operations = plan.Operations.Select(operation => operation with { TargetPath = Move(operation.TargetPath) }).ToArray(),
                Verification = plan.Verification.Select(operation => operation with { TargetPath = Move(operation.TargetPath) }).ToArray(),
                Conflicts = plan.Conflicts.Select(conflict => Path.IsPathRooted(conflict.Path)
                    ? conflict with { Path = Move(conflict.Path) }
                    : conflict).ToArray(),
            }).ToArray(),
            StagingRoot = targetStaging,
            StateRoot = stateRoot,
        };
    }

    // A cache path from the plan must still be the entry this installation names (no other
    // build's tree, no directory swapped in after the plan was made).
    private static bool SamePath(string left, string right) => string.Equals(
        Path.GetFullPath(left).TrimEnd(Path.DirectorySeparatorChar), Path.GetFullPath(right).TrimEnd(Path.DirectorySeparatorChar),
        OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal);

    // The verified cache is the executor's trust anchor: its marker, recorded hash and tree must
    // still agree. A tree changed after the plan must not be materialized as this build.
    private static bool CacheIntact(string cacheDirectory) =>
        VanillaTree.Inspect(cacheDirectory) is not null;

    // The plan's trusted base, checked against its own marker and against the plan: the entry
    // belongs to this store/version, its marker still names the pinned manifest the user saw, and
    // the installation is still the cached build.
    // PAK-146 review: that same marker is the executor's proof. a package's recipes may only carry
    // a game.provision whose store+version+manifest this marker names; anything else would let the
    // executor fetch (and promote over) a build no cache entry here ever verified.
    private static bool BaseStillVerified(string cacheDirectory, InstallationChoice selected, InstalledVersion installed) =>
        VanillaCache.ReadMarker(cacheDirectory) is { } marker
        && marker.Store == selected.Store && marker.Version == installed.Version
        && (PinOf(selected, installed) is not { } pin || marker.ManifestId == pin.ManifestId)
        && VanillaTree.Verify(cacheDirectory, selected.Store, installed.Version, marker.ManifestId) is not null;

    // PAK-146 fail-closed: a package is a COPY of the verified base, so every game.provision it
    // would run is already cached: the execution copies that tree (PlanExecutor.CopyVanilla) under
    // the entry's own marker, its hash and the cache root it must stay inside. A provision naming
    // another store, version or manifest, missing one of the three, or sharing a key with another
    // operation is refused before the lock, the staging directory and the provider — whatever the
    // plan object says, because this reads the operations again. With auto-provisioning disabled
    // (ProvisionBaseAsync) it is also the last net inside a run.
    internal bool ProvisionIsCached(string cacheDirectory, string gameId, IEnumerable<Phaket.Core.Domain.OperationPlan> plans)
    {
        foreach (var plan in plans)
        {
            // Op ids are unique within one recipe's plan; two mods of a pack each have their own
            // "extract" into the same game root, so duplicates are only checked per plan.
            var keys = new HashSet<string>(StringComparer.Ordinal);
            foreach (var operation in plan.Operations)
            {
                if (!keys.Add(operation.OpId + "\0" + operation.TargetPath)) return false;
                if (operation.Kind != "game.provision") continue;
                var parameters = operation.Parameters ?? new Dictionary<string, string>();
                var store = parameters.GetValueOrDefault("store");
                var version = parameters.GetValueOrDefault("version");
                var manifest = parameters.GetValueOrDefault("manifestId");
                if (string.IsNullOrEmpty(store) || string.IsNullOrEmpty(version) || string.IsNullOrEmpty(manifest)) return false;
                var directory = VanillaCache.DirectoryFor(CacheRoot, gameId, store, version);
                if (!SamePath(directory, cacheDirectory)) return false;
                if (!HasCachedVanilla(directory, store, version, manifest)) return false;
            }
        }
        return true;
    }

    // The executor's own reading of "this entry is the build": marker store+version+manifest and
    // the recorded tree hash still equal to the tree on disk (PlanExecutor.HasCachedVanilla).
    // Two independently compiled Phaket assemblies (the app and its tests) still write the same
    // sidecar but type it locally, so a provision is only accepted when both say the same.
    private static bool HasCachedVanilla(string cacheDir, string store, string version, string manifestId) =>
        VanillaCache.ReadMarker(cacheDir) is { } marker
        && marker.Store == store && marker.Version == version && marker.ManifestId == manifestId
        && VanillaCache.ReadTreeHash(cacheDir) is { } recorded
        && recorded == VanillaCache.ComputeTreeHash(cacheDir);

    // A source plan names the tree its operations were computed for. The package tree is the
    // plan's own, and a plan pointed anywhere else is refused instead of moved there. Catalog
    // preparations are not part of this check: they are retargeted per preparation (Retarget,
    // which refuses any target outside the plan root) and may legitimately coexist with a
    // source plan in the same package.
    private static bool ExecuteInThisTree(ModpackInstallPlan plan, string packageRoot) =>
        plan.SourcePlan?.Items.FirstOrDefault()?.ExecutionContext.GameRoot is not { } gameRoot
        || SamePath(gameRoot, packageRoot);

    // BepInEx-style folders are where a mod of any source may write; the game's own files stay
    // outside every writable area.
    private static GameDefinition WithPackageWritableAreas(GameDefinition definition) =>
        definition with { WritableAreas = [.. definition.WritableAreas, "BepInEx/**"] };

    private static async Task<ModpackSourceItem> ToCoreItemAsync(ModpackMod item, GitHubReleaseService github,
        CancellationToken cancellationToken)
    {
        if (item.Source == "github")
        {
            var repo = GitHubReleaseService.ParseRepository(item.Repository);
            if (!long.TryParse(item.AssetId, System.Globalization.NumberStyles.None,
                System.Globalization.CultureInfo.InvariantCulture, out var assetId) || repo is null
                || string.IsNullOrWhiteSpace(item.Tag))
                throw new PhaketException(ErrorCodes.ModSourceInvalid, ("source", "GitHub"), ("detail", "invalid pinned repository, tag, or asset id"));
            if (item.Link is not null && !SourcePolicy.IsGitHubAssetUrl(item.Link))
                throw new PhaketException(ErrorCodes.ModSourceHostNotAllowed,
                    ("host", Uri.TryCreate(item.Link, UriKind.Absolute, out var rejected) ? rejected.Host : "invalid"));
            var releases = await github.GetReleasesAsync(repo, cancellationToken: cancellationToken);
            var release = releases.Releases.FirstOrDefault(candidate => candidate.Tag == item.Tag);
            var asset = release?.Assets.FirstOrDefault(candidate => candidate.Id == assetId);
            if (asset is null || item.Link is not null && !string.Equals(asset.DownloadUrl, item.Link, StringComparison.Ordinal))
                throw new PhaketException(ErrorCodes.ModSourceInvalid, ("source", "GitHub"), ("detail", "pinned release asset no longer matches the selected release"));
            return new ModpackSourceItem("github", item.Name, item.Version, Repo: repo, Tag: item.Tag,
                AssetId: asset.Id, AssetName: asset.Name, DownloadUrl: asset.DownloadUrl, Size: asset.Size, Sha256: item.Sha256);
        }
        if (item.Source == "nexus")
            // ManualPath is only ever set by the local user (see ModpackApiClient trust boundary); the
            // server copy of this field is dropped before it can reach the Core installer.
            return new ModpackSourceItem("nexus", item.Name, item.Version, Url: item.Link,
                PinnedVersion: item.Version, LocalArchivePath: item.ManualPath);
        throw new PhaketException(ErrorCodes.ModSourceInvalid, ("source", item.Source), ("detail", "unsupported source"));
    }

    // The verified cache entry for this installation's build: the installation's own appmanifest
    // names its version, and the entry is trusted only when its recorded hash is the tree on disk.
    // Nothing is fetched here; a missing entry is reported, never downloaded interactively.
    private PlanFacts? PackageFacts(GameCatalogItem game, InstallationChoice selected, out VanillaCacheFacts? cache)
    {
        var installed = InstalledVersionFor(game.Definition.Slug, selected);
        cache = installed is null ? null : CacheEntry(game.Definition.Slug, selected.Store, installed);
        return cache is null ? null : Facts(game, selected, cache, InstalledVersionFor(game.Definition.Slug, selected)!.Version);
    }

    // Facts describe the verified cache (it is what the plan is computed against): its own arch
    // probe, its own files. The build id is the installation's, from the appmanifest.
    private static PlanFacts Facts(GameCatalogItem game, InstallationChoice selected, VanillaCacheFacts cache, string version) =>
        new(OperatingSystem.IsWindows() ? "windows" : "linux", selected.Store, version,
            OperationCatalog.Capabilities, uri => Phaket.Core.Omrl.VirtualUri.TryParse(uri, out var scheme, out var path)
                && scheme == "game" && File.Exists(Path.Combine(cache.CacheDirectory, path)),
            Arch: Phaket.Core.Platforms.InstallationArchProbe.Probe(cache.CacheDirectory, game.Definition)
                ?? (selected.Store == "steam" ? game.Definition.DefaultArch : null),
            // PAK-146 D: the executor's own provisioning keys the cache by the version label; a
            // build id here (a marker never carries one) would describe another tree than the one
            // this plan verified, so the facts name the same label.
            BuildId: null);

    private static string MapCoreError(string code) => code switch
    {
        ErrorCodes.ArchiveFormatUnsupported => "Catalog.InstallArchiveUnsupported",
        ErrorCodes.ArtifactHashMismatch => "Catalog.InstallHashMismatch",
        ErrorCodes.ArtifactSizeMismatch => "Catalog.InstallSizeMismatch",
        ErrorCodes.ModSourceHostNotAllowed => "Catalog.InstallHostNotAllowed",
        ErrorCodes.ModSourceInvalid => "Catalog.InstallPinnedAssetUnavailable",
        // PAK-97: an NW full×dll pair blocks the plan with Core's own (bilingual) message.
        ErrorCodes.ModCompatibilityBlocked => ErrorCodes.ModCompatibilityBlocked,
        ErrorCodes.ArtifactDownloadUnavailable => "Catalog.InstallPinnedAssetUnavailable",
        _ => code.StartsWith("Catalog.", StringComparison.Ordinal) ? code : "Catalog.InstallPlanFailed"
    };

    internal static string GetMappedErrorForTest(string code) => MapCoreError(code);

    private static ModpackInstallPlan Block(string key) => new("", [], [], BlockReason: key);
}
