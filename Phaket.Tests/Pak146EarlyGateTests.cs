using System.IO.Compression;
using System.Net;
using System.Net.Sockets;
using System.Text.Json;
using Avalonia;
using Avalonia.Headless.XUnit;
using Avalonia.Threading;
using Phaket.Core.Catalog;
using Phaket.Core.Domain;
using Phaket.Core.Execution;
using Phaket.Core.Omrl;
using Phaket.Core.Platforms;
using Phaket.Models;
using Phaket.Services;
using Phaket.ViewModels;

namespace Phaket.Tests;

// PAK-146 review: preparation must refuse a plan this build cannot run BEFORE it downloads the
// pack's archives and before it creates packages/staging/modpack-profiles. Fixtures only: a temp
// Steam library, temp app data, a cache the test provisions itself, and a catalog endpoint on the
// loopback. No real install, no Steam.
//
// The page's network counters belong to the service this fixture hands it (its transport and its
// GitHub client), never to the page's own defaults (ModpackCatalogViewModel makes its own catalog
// client, whose answers are not this refusal). The fixture endpoint is a "http://" one: accepted by
// CatalogSettings.IsValid but refused by ModpackApiClient, so the loopback case can only answer the
// fixture's own HttpListener, and there is no loopback at all in an environment that cannot bind
// it (that case uses the fixture's own pack instead of the catalog's).
public sealed class Pak146EarlyGateTests : IDisposable
{
    private const string BuildId = "24302054";
    private const string Manifest = "1298083356997541927";
    private const string Version = "2026.8.18";
    private const string GameId = "among-us";
    private const string Repository = "example/pak146-early-gate";

    private readonly string root = Directory.CreateTempSubdirectory("phaket-pak146-gate-").FullName;
    private string AppData => Path.Combine(root, "appdata");
    private string SteamApps => Path.Combine(root, "steamapps");
    private string VanillaRoot => Path.Combine(SteamApps, "common", "Among Us");

    // The catalog endpoint this page's own client is given (see CatalogSettings): a real local
    // server, so the public tab is filled the way the product fills it. The port is claimed and
    // bound in the constructor, last, by a listener this fixture then holds (a port another process
    // took in between is asked for again, see ClaimPort).
    private readonly string endpoint;
    private HttpListener? listener;
    private Task serving = Task.CompletedTask;
    private readonly List<string> requested = [];

    public Pak146EarlyGateTests()
    {
        // Everything else is a fixture of this temp tree; a failure there would leak it, so the page's
        // port is taken last: the endpoint is only needed once the whole fixture exists.
        GitHubReleaseService.ClearCache();
        SourcePolicy.AllowGitHubRepository(Repository);
        Directory.CreateDirectory(AppData);
        Directory.CreateDirectory(Path.Combine(VanillaRoot, "Among Us_Data"));
        File.WriteAllText(Path.Combine(VanillaRoot, "Among Us_Data", "sharedassets0.assets"), "vanilla assets");
        File.WriteAllText(Path.Combine(VanillaRoot, "Among Us_Data", "level0"), "level");
        // A minimal PE32 header: the plan's own arch probe is a fact, not a guess.
        var bytes = new byte[512];
        void U16(int o, ushort v) => System.Buffers.Binary.BinaryPrimitives.WriteUInt16LittleEndian(bytes.AsSpan(o), v);
        void U32(int o, uint v) => System.Buffers.Binary.BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(o), v);
        U16(0, 0x5a4d); U32(0x3c, 0x80); U32(0x80, 0x4550); U16(0x84, 0x14c); U16(0x94, 224); U16(0x98, 0x10b); U32(0x98 + 92, 16);
        File.WriteAllBytes(Path.Combine(VanillaRoot, "Among Us.exe"), bytes);
        File.WriteAllText(Path.Combine(SteamApps, "appmanifest_945360.acf"), $$"""
            "AppState"
            {
                "appid"		"945360"
                "name"		"Among Us"
                "buildid"		"{{BuildId}}"
                "branch"		"public"
                "manifest"		"1"
                "installdir"	"Among Us"
                "InstalledDepots"
                {
                    "945361"
                    {
                        "manifest"		"{{Manifest}}"
                    }
                }
            }
            """);
        // The build registry only labels the installation's build id; the label keys the cache.
        using var db = new CatalogStore(Path.Combine(AppData, "catalog.db"));
        db.ReplaceAll(JsonSerializer.SerializeToElement(new[]
        {
            new
            {
                id = "early-gate-build", gameId = GameId, store = "steam", versionLabel = Version, buildId = BuildId,
                depotIds = new[] { "945361" }, manifestIds = new[] { Manifest }, branch = "public",
                availabilityStatus = "verified", source = "fixture", sourceReference = "fixture",
                confidence = 1.0, provenance = "fixture",
            }
        }), 1, null);
        // The public tab asks the catalog over the page's real client: this endpoint answers it. The
        // port is claimed and bound here and held by this fixture, so the page of a test that runs
        // next on the same address finds it taken instead of reading another test's answer.
        var port = ClaimPort();
        try
        {
            endpoint = $"http://127.0.0.1:{port}/";
            listener = new HttpListener();
            listener.Prefixes.Add(endpoint);
            listener.Start();
        }
        catch (HttpListenerException ex)
        {
            // No loopback listener in this environment: the page is still given an endpoint, and the
            // answers the tests assert are the fixture's own ones (no catalog is needed for them).
            listener?.Close();
            listener = null;
            endpoint = CatalogSettings.DefaultEndpoint;
            serving = Task.CompletedTask;
            endpointUnavailable = ex;
            return;
        }
        serving = ServeAsync();
    }

    // Why the fixture endpoint is not the loopback one, if it could not be bound.
    private readonly HttpListenerException? endpointUnavailable;

    // A loopback port the fixture binds itself; a port another process took in between is asked
    // for again instead of failing the fixture (the listener is what proves the claim).
    private int ClaimPort()
    {
        for (var attempt = 0; ; attempt++)
        {
            var port = FreePort();
            var probe = new HttpListener();
            probe.Prefixes.Add($"http://127.0.0.1:{port}/");
            try { probe.Start(); probe.Close(); return port; }
            catch (HttpListenerException) when (attempt < 5) { probe.Close(); }
        }
    }

    private static int FreePort()
    {
        using var probe = new TcpListener(IPAddress.Loopback, 0);
        probe.Start();
        return ((IPEndPoint)probe.LocalEndpoint).Port;
    }

    public void Dispose()
    {
        // The shared GitHub cache is process-wide: this fixture's own repository entry is dropped
        // with it, so another test's probe list is left as it was found.
        SourcePolicy.AllowGitHubRepository(Repository, allow: false);
        if (listener is null) { DeleteTree(); return; }
        // The loop ends only when it is told to: closing the listener before waiting makes
        // GetContextAsync answer with an exception, which is the loop's own end.
        listener.Close();
        try { serving.Wait(TimeSpan.FromSeconds(5)); }
        catch (AggregateException ex) { throw new IOException($"catalog endpoint did not stop: {endpoint}", ex); }
        DeleteTree();
    }

    private void DeleteTree()
    {
        if (!Directory.Exists(root)) return;
        try { Directory.Delete(root, recursive: true); }
        catch (IOException ex) { throw new IOException($"temp tree could not be removed: {root}", ex); }
        catch (UnauthorizedAccessException ex) { throw new IOException($"temp tree could not be removed: {root}", ex); }
    }

    // A verified cache entry the product really uses for a test's app data: ModpackInstallService
    // keeps a non-default app data's cache under appDataRoot/vanilla-cache (VanillaCache.DefaultRoot
    // is the user's own). Any other path is simply "no cache entry", and the plan would be a preview.
    private string CacheRoot => Path.Combine(AppData, "vanilla-cache");

    // The verified cache entry for the fixture installation: a copy of its vanilla tree.
    private void ProvisionCache()
    {
        var cache = VanillaCache.DirectoryFor(CacheRoot, GameId, "steam", Version);
        Directory.CreateDirectory(Path.Combine(cache, "Among Us_Data"));
        // The executable must byte-match the cache: copy the very bytes the installation has.
        foreach (var relative in new[] { "Among Us.exe", Path.Combine("Among Us_Data", "sharedassets0.assets"),
                     Path.Combine("Among Us_Data", "level0") })
            File.Copy(Path.Combine(VanillaRoot, relative), Path.Combine(cache, relative), overwrite: true);
        VanillaCache.WriteMarker(cache, new VanillaCacheMarker("steam", Version, Manifest, "fixture", DateTimeOffset.UtcNow));
    }

    private GameCatalogItem Game()
    {
        var game = new GameCatalogItem(GameDefinitions.LoadAll().Single(item => item.Slug == GameId), "", "");
        game.Installations.Add(new SteamInstallation(new Installation("test", "steam-edition", VanillaRoot),
            new SteamAppManifest("945360", "Among Us", BuildId, "public", "1", "Among Us", 1),
            new SteamLibrary(root, false), GameAvailability.Installed));
        return game;
    }

    private static byte[] Zip(string entry, string text)
    {
        using var output = new MemoryStream();
        using (var archive = new ZipArchive(output, ZipArchiveMode.Create, true))
        using (var writer = new StreamWriter(archive.CreateEntry(entry).Open())) writer.Write(text);
        return output.ToArray();
    }

    // Any archive read fails the test: the early gate must answer before it happens.
    private sealed class NoFetchTransport : IPackageTransport
    {
        public int Requests { get; private set; }

        public Task<Stream> OpenReadAsync(string source, CancellationToken cancellationToken)
        {
            Requests++;
            throw new InvalidOperationException($"an archive was fetched before the refusal: {source}");
        }
    }

    // Answers the pack's one pinned release query and fails on anything else.
    private sealed class ReleaseHandler(byte[] archive) : HttpMessageHandler
    {
        public int Requests { get; private set; }

        // Setter is internal to the fixture: EndpointOnlyHandler counts a request that left it.
        public int Downloads { get; set; }

        // HttpMessageHandler.SendAsync is protected: the wrapper hands the request to this method.
        public Task<HttpResponseMessage> AnswerAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            SendAsync(request, cancellationToken);

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var path = request.RequestUri?.AbsolutePath ?? "";
            // Releases are answered; an archive download is counted and fails the test.
            if (!path.StartsWith("/repos/" + Repository + "/releases", StringComparison.Ordinal))
            {
                Downloads++;
                throw new InvalidOperationException($"an archive was fetched before the refusal: {request.RequestUri}");
            }
            Requests++;
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new ByteArrayContent(JsonSerializer.SerializeToUtf8Bytes(new[]
                {
                    new
                    {
                        id = 7, tag_name = "v1.0.0", name = "Release", published_at = "2026-01-01T00:00:00Z",
                        prerelease = false, draft = false,
                        assets = new[]
                        {
                            new
                            {
                                id = 42, name = "mod.zip", size = archive.Length,
                                browser_download_url = $"https://github.com/{Repository}/releases/download/v1.0.0/mod.zip",
                            },
                        },
                    },
                }))
            });
        }
    }

    // The fixture's own GitHub: the page's service reads releases through a client of the
    // fixture's loopback endpoint, so any request that is not that endpoint (a cascade to
    // github.com in particular) stops the test instead of leaving LAN for the real network.
    // Everything the page's client asks the endpoint is handed to the release handler.
    private sealed class EndpointOnlyHandler(ReleaseHandler releases) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            if (request.RequestUri is not { } uri || !uri.IsLoopback)
            {
                releases.Downloads++;
                throw new InvalidOperationException($"a request left the fixture: {request.RequestUri}");
            }
            return releases.AnswerAsync(request, cancellationToken);
        }
    }

    private static ModpackDefinition Pack() => new()
    {
        Id = "pak146-early-gate", Name = "Early gate pack", Author = "Test", Version = "1", GameId = GameId,
        Items = [GateItem(Repository)]
    };

    // Every directory a prepare would create; a fresh app data has none of them.
    private string[] CreatedDirectories() =>
    [
        .. new[]
        {
            Path.Combine(AppData, "packages"), Path.Combine(AppData, "staging"), Path.Combine(AppData, "modpack-profiles"),
        }.Where(Directory.Exists),
    ];

    private ModpackInstallService Service(NoFetchTransport transport, ReleaseHandler handler)
    {
        var client = new HttpClient(handler);
        return new ModpackInstallService(AppData, packageTransport: transport,
            githubService: new GitHubReleaseService(client));
    }

    // The pack's one enabled item. The public pack (see Wire) is read from the fixture's catalog
    // exactly this way: snapshot.items carries no enabled flag and the parser's default is true,
    // so a plan made over it is never "InstallEmpty". A fixture that dropped the flag would make
    // the plan that very default, and this test would then be about the wrong refusal.
    private static ModpackMod GateItem(string repository, string tag = "v1.0.0") => new()
    {
        Name = "Gate Mod", Version = "1", Source = "github", Repository = repository,
        Tag = tag, AssetId = "42",
        Link = $"https://github.com/{repository}/releases/download/{tag}/mod.zip",
    };

    [Fact]
    public async Task Cached_base_refuses_before_any_archive_or_directory()
    {
        ProvisionCache();
        var transport = new NoFetchTransport();
        var handler = new ReleaseHandler(Zip("BepInEx/plugins/Gate Mod/mod.dll", "fixture"));
        var service = Service(transport, handler);

        var plan = await service.PrepareAsync(Game(), Pack(), TestContext.Current.CancellationToken);

        // The refusal is the engine's own code; the page maps it to the package words.
        Assert.Equal(PackageMaterializer.DisabledCode, plan.BlockReason);
        Assert.False(plan.CanInstall);
        Assert.False(plan.CanFetch);
        // Nothing of the plan was built: no preparations, no source plan, no tree named.
        Assert.Empty(plan.Preparations);
        Assert.Null(plan.SourcePlan);
        Assert.Null(plan.PackageGameRoot);
        Assert.Null(plan.VanillaCacheDirectory);
        Assert.Empty(plan.Steps);
        Assert.Empty(plan.Warnings);
        // Zero transport: not even the release query was made, let alone the archive.
        Assert.Equal(0, transport.Requests);
        Assert.Equal(0, handler.Requests);
        // No directory was created in the temp app data by this prepare.
        Assert.Empty(CreatedDirectories());
    }

    [Fact]
    public async Task Installation_that_no_longer_matches_the_cache_keeps_the_unverified_words()
    {
        ProvisionCache();
        // An edited game file: the cache is this build, the installation is not, so the user gets
        // the reason they can act on instead of "the feature is off".
        File.WriteAllText(Path.Combine(VanillaRoot, "Among Us_Data", "level0"), "edited");
        var transport = new NoFetchTransport();
        var handler = new ReleaseHandler(Zip("BepInEx/plugins/Gate Mod/mod.dll", "fixture"));
        var service = Service(transport, handler);

        var plan = await service.PrepareAsync(Game(), Pack(), TestContext.Current.CancellationToken);

        Assert.Equal("Catalog.InstallBaseUnverified", plan.BlockReason);
        Assert.False(plan.CanInstall);
        Assert.Equal(0, transport.Requests);
        Assert.Empty(CreatedDirectories());
    }

    [Fact]
    public async Task Absent_cache_keeps_its_preview_and_reads_nothing()
    {
        var transport = new NoFetchTransport();
        var handler = new ReleaseHandler(Zip("BepInEx/plugins/Gate Mod/mod.dll", "fixture"));
        var service = Service(transport, handler);

        var plan = await service.PrepareAsync(Game(), Pack(), TestContext.Current.CancellationToken);

        // The preview is the page's consent question: it names the exact build, and the page then
        // refuses the fetch itself (provisioning is off). No archive is fetched by the prepare.
        Assert.True(plan.BaseFetchRequired, plan.BlockReason);
        Assert.Null(plan.BlockReason);
        Assert.False(plan.CanInstall);
        Assert.Equal(0, transport.Requests);
        Assert.Empty(CreatedDirectories());
    }

    [AvaloniaTheory]
    [InlineData("pl-PL")]
    [InlineData("en")]
    public async Task Page_refuses_the_early_answer_in_both_languages_without_fetching(string current)
    {
        // A real headless fact, never a skipped one: the page is built on Avalonia's UI thread, so
        // this test cannot pass itself by returning early.
        ProvisionCache();
        // The page's own client is given this endpoint, so its public tab is filled by a catalog.
        // The setting is asserted to be this fixture's exact endpoint. Without a loopback listener
        // in this environment there is no catalog to read: the test says so and uses its own pack
        // instead of asserting the list, so nothing here goes near the product's stage endpoint.
        var local = endpointUnavailable is null;
        var settings = CatalogSettings.SettingsFile(AppData);
        Directory.CreateDirectory(Path.GetDirectoryName(settings)!);
        File.WriteAllText(settings, JsonSerializer.Serialize(new { catalogEndpoint = endpoint }));
        Assert.Equal(endpoint, CatalogSettings.Load(settings));
        Assert.Equal(local, endpoint.StartsWith("http://127.0.0.1:", StringComparison.Ordinal));
        var language = LocalizationService.Instance.CurrentLanguage;
        try
        {
            LocalizationService.Instance.CurrentLanguage = current;
            var transport = new NoFetchTransport();
            var handler = new ReleaseHandler(Zip("BepInEx/plugins/Gate Mod/mod.dll", "fixture"));
            // The page's real service, over this fixture's GitHub. The transport is the one bound to
            // the service's own GitHub client: nothing answered by the fixture's loopback endpoint
            // can fall back to the real github.com, so the zero counted below is the page's own.
            using var github = new HttpClient(new EndpointOnlyHandler(handler));
            var service = new ModpackInstallService(AppData, packageTransport: transport,
                githubService: new GitHubReleaseService(github));
            // A fresh page per language: one that refused a pack keeps that refusal.
            using var viewModel = new ModpackCatalogViewModel(Game(), AppData, api: null, installer: service, autoLoad: false);
            // The public tab lists the catalog's pack; the page's own command selects it. The page
            // reads the pack's detail for a public pack asynchronously (it answers a user selecting
            // it, whatever thread its answer arrives on), so that read is waited for on this thread:
            // without the detail's item the pack is "empty", not "package only". Nothing is fetched
            // or written by that read.
            if (local)
            {
                viewModel.ShowPublicPacksCommand.Execute(null);
                await viewModel.RefreshPublicCommand.ExecuteAsync(null);
                Assert.True(Served >= 1, "the public catalog was never asked");
                viewModel.SelectPackCommand.Execute(viewModel.VisiblePacks.Single());
                // The answer is queued for this thread: pumping the loop lets it be applied, exactly
                // as the page does.
                var deadline = DateTime.UtcNow.AddSeconds(20);
                while (viewModel.SelectedPack is not { Items.Count: > 0 } && DateTime.UtcNow < deadline)
                {
                    Dispatcher.UIThread.RunJobs();
                    await Task.Delay(5);
                }
                Assert.NotEmpty(viewModel.SelectedPack!.Items);
                // The parsed item is the plan's own input: an item the product would drop as
                // disabled (or one it never read) would make the service answer "InstallEmpty"
                // instead of the engine's package code, so the fixture's one refusal is checked
                // here before it runs.
                var served = Assert.Single(viewModel.SelectedPack.Items);
                Assert.True(served.Enabled);
                Assert.Equal("github", served.Source);
                Assert.Equal(Repository, served.Repository);
                Assert.Equal("42", served.AssetId);
            }
            else
            {
                // No loopback listener here: the pack is the fixture's own, read directly. The plan
                // is the same one the catalog would have produced (the service is the page's).
                viewModel.SelectedPack = Pack();
            }
            await viewModel.StartInstallCommand.ExecuteAsync(null);

            Assert.Equal("Catalog.InstallPackageUnavailable", viewModel.InstallErrorKey);
            Assert.Null(viewModel.InstallErrorDetail);
            Assert.True(viewModel.IsFailureFinal);
            Assert.False(string.IsNullOrWhiteSpace(viewModel.InstallErrorText));
            Assert.NotEqual("Catalog.InstallPackageUnavailable", viewModel.InstallErrorText);
            // The code the engine answered with is never drawn: the page maps it to the package words.
            Assert.Equal(LocalizationService.Instance["Catalog.InstallPackageUnavailable"], viewModel.InstallErrorText);
            Assert.DoesNotContain("PACKAGE_", viewModel.InstallErrorText, StringComparison.Ordinal);
            // The refusal is parked with its pack: the button is off for it, and another pack still
            // offers one.
            Assert.False(viewModel.CanInstallButton);
            viewModel.CloseFailureCommand.Execute(null);
            Assert.False(viewModel.IsFailureOpen);
            Assert.False(viewModel.CanInstallButton);
            // Asking again shows the same words instead of planning (or refusing) a second time.
            await viewModel.StartInstallCommand.ExecuteAsync(null);
            Assert.Equal("Catalog.InstallPackageUnavailable", viewModel.InstallErrorKey);
            Assert.Equal(LocalizationService.Instance["Catalog.InstallPackageUnavailable"], viewModel.InstallErrorText);
            // And the panel it reopens says the same thing (the parked answer, not the engine's code).
            Assert.True(viewModel.IsFailureOpen);
            Assert.True(viewModel.IsFailureFinal);
            Assert.Equal(LocalizationService.Instance["Catalog.InstallPackageUnavailable"], viewModel.InstallErrorText);
            Assert.Equal(0, transport.Requests);
            Assert.Equal(0, handler.Requests);
            Assert.Empty(CreatedDirectories());
        }
        finally
        {
            LocalizationService.Instance.CurrentLanguage = language;
        }
    }

    // The public catalog's one package, answered by this fixture's endpoint (see endpoint). It is
    // a distinct instance from the fixture's own pack: the page asks the catalog for it. Its
    // snapshot carries the same one github item, so the plan this page reads is a real one and not
    // "the pack has no mod". snapshot.items carries no enabled flag: the parser's default is true,
    // which the page test asserts after the parse (GateItem is that same item as a fixture). The
    // release is never asked (the refusal comes first).
    private static object Wire(string tag = "v1.0.0") => new
    {
        slug = "pak146-gate", name = "Public gate pack", author = "Test", gameId = GameId,
        latestVersion = 1, version = 1,
        snapshot = new
        {
            items = new[]
            {
                new
                {
                    modName = "Gate Mod", modVersion = "1", source = "github", repo = Repository,
                    tag, assetId = "42", modId = (string?)null, link = (string?)null, manualPath = (string?)null,
                    dependencies = Array.Empty<string>(), rules = Array.Empty<object>(),
                },
            },
        },
    };

    // What the page's client asked the catalog (the search and the details of its one package).
    private int Served => requested.Count;

    // A real local endpoint: the page's own client reads the catalog through it, so the public
    // tab is filled the way the product fills it. The loop ends when Dispose closes the listener.
    private async Task ServeAsync()
    {
        var loop = listener!;
        while (true)
        {
            HttpListenerContext context;
            try { context = await loop.GetContextAsync(); }
            catch (Exception ex) when (ex is HttpListenerException or ObjectDisposedException or InvalidOperationException) { return; }
            _ = Task.Run(() => AnswerAsync(context));
        }
    }

    private async Task AnswerAsync(HttpListenerContext context)
    {
        var path = context.Request.Url?.AbsolutePath ?? "";
        // Only the catalog is asked. A test that ended may still see one of these return: the list
        // and its detail may be answered by two runs, and the socket of one of them may be gone.
        lock (requested) requested.Add(path);
        var options = new JsonSerializerOptions(JsonSerializerDefaults.Web);
        var (status, body) = path switch
        {
            "/packages" => (HttpStatusCode.OK, JsonSerializer.SerializeToUtf8Bytes(new
            {
                packages = new[] { Wire() }, nextCursor = (string?)null,
            }, options)),
            // A detail whose item names assets this fixture's GitHub does not have: the plan is
            // refused before any release, so the item is never fetched and that tag is never answered.
            "/packages/pak146-gate" => (HttpStatusCode.OK, JsonSerializer.SerializeToUtf8Bytes(Wire("v9.9.9"), options)),
            _ => (HttpStatusCode.NotFound, Array.Empty<byte>()),
        };
        context.Response.StatusCode = (int)status;
        try
        {
            await context.Response.OutputStream.WriteAsync(body);
            context.Response.Close();
        }
        catch (Exception ex) when (ex is HttpListenerException or ObjectDisposedException or IOException) { }
    }
}