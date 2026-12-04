using Phaket.Core.Catalog;

namespace Phaket.Core.Tests;

public class ModCatalogClientTests
{
    private sealed class FakeTransport : ICatalogTransport
    {
        public Queue<CatalogResponse> Responses { get; } = new();
        public List<(string Path,string? ETag)> Requests { get; } = [];
        public Task<CatalogResponse> GetAsync(string path,string? ifNoneMatch,CancellationToken cancellationToken)
        { Requests.Add((path,ifNoneMatch)); return Task.FromResult(Responses.Dequeue()); }
    }
    private sealed class BlockingTransport : ICatalogTransport
    {
        public TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public async Task<CatalogResponse> GetAsync(string path, string? ifNoneMatch, CancellationToken cancellationToken)
        {
            Entered.TrySetResult();
            await Release.Task.WaitAsync(cancellationToken);
            return new(200, null, Page(Mod("a")));
        }
    }

    [Fact]
    public async Task ConcurrentStoresWaitAndReuseOnlyFreshGameSnapshot()
    {
        var dir = Directory.CreateTempSubdirectory("catalog-lock-").FullName;
        try
        {
            var path = Path.Combine(dir, "db.sqlite");
            using var first = new ModCatalogStore(path);
            using var second = new ModCatalogStore(Path.Combine(dir, ".", "db.sqlite"));
            var slow = new BlockingTransport();
            var other = new FakeTransport();
            var a = new ModCatalogClient(slow, first);
            var b = new ModCatalogClient(other, second);
            var running = a.SyncAsync("among-us");
            await slow.Entered.Task.WaitAsync(TestContext.Current.CancellationToken);
            var waiting = b.SyncAsync("among-us", true, TestContext.Current.CancellationToken);
            await Task.Delay(150, TestContext.Current.CancellationToken);
            Assert.False(waiting.IsCompleted);
            slow.Release.SetResult();
            await running;
            await waiting;
            Assert.Empty(other.Requests);
            other.Responses.Enqueue(new(200, null, Page(Mod("v", "valheim"), revision: 2)));
            await b.SyncAsync("valheim", true, TestContext.Current.CancellationToken);
            Assert.Single(other.Requests);
            other.Responses.Enqueue(new(200, null, "{\"reset\":false,\"revision\":2,\"changes\":[]}"));
            await b.SyncAsync("valheim", TestContext.Current.CancellationToken);
            Assert.Equal(2, other.Requests.Count);
        }
        finally { Directory.Delete(dir, true); }
    }

    [Fact]
    public async Task LockWaitCanBeCancelledAndExceptionReleasesLock()
    {
        var dir = Directory.CreateTempSubdirectory("catalog-lock-").FullName;
        try
        {
            var path = Path.Combine(dir, "db.sqlite");
            using var first = new ModCatalogStore(path);
            using var second = new ModCatalogStore(path);
            var slow = new BlockingTransport();
            var running = new ModCatalogClient(slow, first).SyncAsync("among-us");
            await slow.Entered.Task.WaitAsync(TestContext.Current.CancellationToken);
            using var cancel = new CancellationTokenSource(200);
            var other = new FakeTransport();
            var client = new ModCatalogClient(other, second);
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => client.SyncAsync("among-us", cancel.Token));
            slow.Release.SetResult();
            await running;
            other.Responses.Enqueue(new(500, null, null));
            await Assert.ThrowsAsync<HttpRequestException>(() => client.SyncAsync("among-us"));
            other.Responses.Enqueue(new(200, null, "{\"reset\":false,\"revision\":1,\"changes\":[]}"));
            await client.SyncAsync("among-us");
        }
        finally { Directory.Delete(dir, true); }
    }

    [Theory]
    [InlineData("2099-01-01T00:00:00Z")]
    [InlineData("2000-01-01T00:00:00Z")]
    [InlineData("invalid")]
    public async Task InvalidOrStaleTimestampDoesNotSkipSync(string timestamp)
    {
        var (transport, store, client, dir) = Setup();
        try
        {
            transport.Responses.Enqueue(new(200, null, Page(Mod("a"))));
            await client.SyncAsync("among-us", TestContext.Current.CancellationToken);
            using (var db = new Microsoft.Data.Sqlite.SqliteConnection($"Data Source={Path.Combine(dir, "db.sqlite")};Pooling=False"))
            {
                db.Open();
                using var command = db.CreateCommand();
                command.CommandText = "UPDATE mod_meta SET value=$value WHERE key='lastSync:among-us'";
                command.Parameters.AddWithValue("$value", timestamp);
                command.ExecuteNonQuery();
            }
            transport.Responses.Enqueue(new(200, null, "{\"reset\":false,\"revision\":1,\"changes\":[]}"));
            await client.SyncAsync("among-us", true, TestContext.Current.CancellationToken);
            Assert.Equal(2, transport.Requests.Count);
        }
        finally { Clean(store, dir); }
    }

    private static string Mod(string id,string game="among-us") => System.Text.Json.JsonSerializer.Serialize(new ThunderstoreMod(id,game,"ns",id,$"ns-{id}","","owner","https://example.test",null,false,DateTimeOffset.Parse("2026-01-01T00:00:00Z"),new ThunderstoreVersion("1.0.0",$"ns-{id}-1.0.0","https://example.test/mod",1,DateTimeOffset.Parse("2026-01-01T00:00:00Z"),[])));
    private static string Page(string mod,string? cursor=null,long revision=1) => "{\"revision\":"+revision+",\"mods\":["+mod+"],\"nextCursor\":"+(cursor is null?"null":System.Text.Json.JsonSerializer.Serialize(cursor))+"}";
    private static (FakeTransport T,ModCatalogStore S,ModCatalogClient C,string Dir) Setup()
    { var dir=Directory.CreateTempSubdirectory("mod-catalog-").FullName; var t=new FakeTransport(); var s=new ModCatalogStore(Path.Combine(dir,"db.sqlite")); return(t,s,new(t,s),dir); }
    private static void Clean(ModCatalogStore s,string d) { s.Dispose(); Directory.Delete(d,true); }

    [Fact]
    public void EndpointPathsAreStableIsolatedAndRejectCredentials()
    {
        var dir = Directory.CreateTempSubdirectory("endpoint-cache-").FullName;
        try
        {
            string PathFor(string url) => ModCatalogStore.PathForEndpoint(dir, new Uri(url));
            var first = PathFor("https://EXAMPLE.test:443/base");
            Assert.Equal(first, PathFor("https://example.test/base"));
            foreach (var url in new[] { "http://example.test/base", "https://example.test:444/base", "https://example.test/other", "https://other.test/base" })
                Assert.NotEqual(first, PathFor(url));
            Assert.Throws<ArgumentException>(() => PathFor("https://user:password@example.test/base"));
            using var a = new ModCatalogStore(first);
            using var b = new ModCatalogStore(PathFor("https://other.test/base"));
            a.MarkSynced("among-us");
            Assert.Null(b.GameLastSync("among-us"));
        }
        finally { Directory.Delete(dir, true); }
    }

    [Fact]
    public void ValidateEndpointRejectsMismatchedStoreAndHttpTransport()
    {
        var dir = Directory.CreateTempSubdirectory("endpoint-validation-").FullName;
        try
        {
            const string a = "https://a.example.test/";
            const string b = "https://b.example.test/";
            using var store = new ModCatalogStore(ModCatalogStore.PathForEndpoint(dir, new Uri(a)));
            using var http = new HttpClient { BaseAddress = new Uri(b) };
            var client = new ModCatalogClient(new HttpCatalogTransport(http), store);
            Assert.Throws<ArgumentException>(() => client.ValidateEndpoint(b, dir));
            Assert.Throws<ArgumentException>(() => client.ValidateEndpoint(a, dir));
            http.BaseAddress = new Uri(a);
            client.ValidateEndpoint(a, dir);
        }
        finally { Directory.Delete(dir, true); }
    }

    [Fact]
    public async Task GameSyncTimesChangeOnlyAfterSuccessfulSync()
    {
        var (t, s, c, d) = Setup();
        try
        {
            t.Responses.Enqueue(new(200, "au", Page(Mod("a"))));
            await c.SyncAsync("among-us", TestContext.Current.CancellationToken);
            var first = s.GameLastSync("among-us");
            Assert.NotNull(first);
            Assert.Null(s.GameLastSync("valheim"));
            t.Responses.Enqueue(new(200, "vh", Page(Mod("v", "valheim"), revision: 2)));
            await c.SyncAsync("valheim", TestContext.Current.CancellationToken);
            var other = s.GameLastSync("valheim");
            Assert.NotNull(other);
            t.Responses.Enqueue(new(200, null, "{\"reset\":false,\"revision\":3,\"changes\":[]}"));
            await c.SyncAsync("among-us", TestContext.Current.CancellationToken);
            Assert.True(s.GameLastSync("among-us") >= first);
            Assert.Equal(other, s.GameLastSync("valheim"));
            var afterDelta = s.GameLastSync("among-us");
            t.Responses.Enqueue(new(500, null, null));
            await Assert.ThrowsAsync<HttpRequestException>(() => c.SyncAsync("among-us", TestContext.Current.CancellationToken));
            Assert.Equal(afterDelta, s.GameLastSync("among-us"));
            t.Responses.Enqueue(new(410, null, null));
            t.Responses.Enqueue(new(304, null, null));
            await c.SyncAsync("among-us", TestContext.Current.CancellationToken);
            Assert.True(s.GameLastSync("among-us") >= afterDelta);
            Assert.Equal(other, s.GameLastSync("valheim"));
        }
        finally { Clean(s, d); }
    }

    [Fact] public async Task SnapshotPaginatesAndRetainsOtherGames()
    { var(t,s,c,d)=Setup(); try { t.Responses.Enqueue(new(200,"e1",Page(Mod("a"),"next"))); t.Responses.Enqueue(new(200,"e2",Page(Mod("b"),null,2))); await c.SyncAsync("among-us", cancellationToken: TestContext.Current.CancellationToken); Assert.Equal(2,s.GetMods("among-us").Count); Assert.Null(t.Requests[1].ETag); t.Responses.Enqueue(new(200,null,Page(Mod("v","valheim")))); await c.SyncAsync("valheim", cancellationToken: TestContext.Current.CancellationToken); Assert.Equal(2,s.GetMods("among-us").Count); Assert.Single(s.GetMods("valheim")); } finally { Clean(s,d); } }
    [Fact] public async Task NotModifiedMarksSyncAndDeltaErrorsAreNotSilent()
    { var(t,s,c,d)=Setup(); try { var before=DateTimeOffset.UtcNow; t.Responses.Enqueue(new(200,"e",Page(Mod("a")))); await c.SyncAsync("among-us", cancellationToken: TestContext.Current.CancellationToken); t.Responses.Enqueue(new(304,null,null)); await Assert.ThrowsAsync<HttpRequestException>(()=>c.SyncAsync("among-us", cancellationToken: TestContext.Current.CancellationToken)); Assert.True(s.LastSync>=before); t.Responses.Enqueue(new(500,null,null)); await Assert.ThrowsAsync<HttpRequestException>(()=>c.SyncAsync("among-us", cancellationToken: TestContext.Current.CancellationToken)); } finally { Clean(s,d); } }
    [Fact] public async Task DeltaAppliesUpsertsAndTombstones()
    { var(t,s,c,d)=Setup(); try { t.Responses.Enqueue(new(200,null,Page(Mod("a")))); await c.SyncAsync("among-us", cancellationToken: TestContext.Current.CancellationToken); t.Responses.Enqueue(new(200,null,$$"""{"reset":false,"revision":2,"changes":[{"op":"upsert","mod":{{Mod("b")}}},{"op":"tombstone","id":"a"}]}""")); await c.SyncAsync("among-us", cancellationToken: TestContext.Current.CancellationToken); Assert.Equal("b",Assert.Single(s.GetMods("among-us")).Id); } finally { Clean(s,d); } }
    [Theory] [InlineData(410)] [InlineData(200)] public async Task ContinuityLossOrResetUsesSnapshot(int status)
    { var(t,s,c,d)=Setup(); try { t.Responses.Enqueue(new(200,null,Page(Mod("a")))); await c.SyncAsync("among-us", cancellationToken: TestContext.Current.CancellationToken); t.Responses.Enqueue(new(status,null,status == 200 ? "{\"reset\":true,\"revision\":0,\"changes\":[]}" : null)); t.Responses.Enqueue(new(200,null,Page(Mod("a"),null,2))); await c.SyncAsync("among-us", cancellationToken: TestContext.Current.CancellationToken); Assert.Single(s.GetMods("among-us")); } finally { Clean(s,d); } }
    [Fact] public async Task NullDeltaBodyFailsAndUnknownGameIsRejected()
    { var(t,s,c,d)=Setup(); try { t.Responses.Enqueue(new(200,null,null)); await Assert.ThrowsAsync<HttpRequestException>(()=>c.SyncAsync("among-us", cancellationToken: TestContext.Current.CancellationToken)); await Assert.ThrowsAsync<ArgumentException>(()=>c.SyncAsync("unknown", cancellationToken: TestContext.Current.CancellationToken)); } finally { Clean(s,d); } }
    [Fact] public async Task DetailsAreCachedOfflineAnd404HasCode()
    { var(t,s,c,d)=Setup(); try { var json=$$"""{"mod":{{Mod("a")}},"versions":[{"versionNumber":"1.0.0","fullName":"ns-a-1.0.0","downloadUrl":"https://example.test/mod","fileSize":1,"dateCreated":"2026-01-01T00:00:00Z","dependencies":[],"isActive":true}]}"""; t.Responses.Enqueue(new(200,null,json)); Assert.Single((await c.GetModAsync("a", cancellationToken: TestContext.Current.CancellationToken)).Versions); t.Responses.Enqueue(new(503,null,null)); Assert.NotNull(await c.GetModAsync("a", cancellationToken: TestContext.Current.CancellationToken)); t.Responses.Enqueue(new(404,null,null)); var error=await Assert.ThrowsAsync<HttpRequestException>(()=>c.GetModAsync("missing", cancellationToken: TestContext.Current.CancellationToken)); Assert.Equal("MOD_NOT_FOUND",error.Message); t.Responses.Enqueue(new(503,null,null)); var absent=await Assert.ThrowsAsync<HttpRequestException>(()=>c.GetModAsync("absent", cancellationToken: TestContext.Current.CancellationToken)); Assert.Equal("MOD_DETAILS_UNAVAILABLE",absent.Message); } finally { Clean(s,d); } }
    private static string CamelMod(string id,string game="among-us") => System.Text.Json.JsonSerializer.Serialize(new { id, gameId=game, @namespace="ns", name=id, fullName=$"ns-{id}", description="", owner="owner", packageUrl="https://example.test", iconUrl=(string?)null, isDeprecated=false, dateUpdated="2026-01-01T00:00:00Z", latest=new { versionNumber="1.0.0", fullName=$"ns-{id}-1.0.0", downloadUrl="https://example.test/mod", fileSize=1, dateCreated="2026-01-01T00:00:00Z", dependencies=Array.Empty<string>() } });

    [Fact] public async Task CamelCaseSnapshotAndDetailsDeserialize()
    { var(t,s,c,d)=Setup(); try { t.Responses.Enqueue(new(200,"au",Page(CamelMod("a")))); await c.SyncAsync("among-us", cancellationToken: TestContext.Current.CancellationToken); Assert.Equal("a",Assert.Single(s.GetMods("among-us")).Id); var details="{\"mod\":"+CamelMod("a")+",\"versions\":[{\"versionNumber\":\"1.0.0\",\"fullName\":\"ns-a-1.0.0\",\"downloadUrl\":\"https://example.test/mod\",\"fileSize\":1,\"dateCreated\":\"2026-01-01T00:00:00Z\",\"dependencies\":[]}]}"; t.Responses.Enqueue(new(200,null,details)); Assert.Equal("1.0.0",(await c.GetModAsync("a", cancellationToken: TestContext.Current.CancellationToken)).Versions[0].VersionNumber); } finally { Clean(s,d); } }

    [Fact] public async Task EachGameGetsSnapshotAndUsesItsOwnEtag()
    { var(t,s,c,d)=Setup(); try { t.Responses.Enqueue(new(200,"au",Page(CamelMod("a")))); await c.SyncAsync("among-us", cancellationToken: TestContext.Current.CancellationToken); // PAK-51: an empty delta must still advance the revision; the server answers 410 (too old) when since == current.
      t.Responses.Enqueue(new(200,null,"{\"reset\":false,\"revision\":2,\"changes\":[]}")); await c.SyncAsync("among-us", cancellationToken: TestContext.Current.CancellationToken); t.Responses.Enqueue(new(200,"vh",Page(CamelMod("v","valheim"),revision:3))); await c.SyncAsync("valheim", cancellationToken: TestContext.Current.CancellationToken); Assert.Single(s.GetMods("among-us")); Assert.Single(s.GetMods("valheim")); Assert.Null(t.Requests[2].ETag); } finally { Clean(s,d); } }

    [Fact] public async Task GlobalTombstoneRemovesModAcrossGames()
    { var(t,s,c,d)=Setup(); try { t.Responses.Enqueue(new(200,"au",Page(CamelMod("a")))); await c.SyncAsync("among-us", cancellationToken: TestContext.Current.CancellationToken); t.Responses.Enqueue(new(200,"vh",Page(CamelMod("v","valheim"),revision:2))); await c.SyncAsync("valheim", cancellationToken: TestContext.Current.CancellationToken); t.Responses.Enqueue(new(200,null,"{\"reset\":false,\"revision\":3,\"changes\":[{\"op\":\"tombstone\",\"id\":\"a\"}]}")); await c.SyncAsync("valheim", cancellationToken: TestContext.Current.CancellationToken); Assert.Empty(s.GetMods("among-us")); Assert.Single(s.GetMods("valheim")); } finally { Clean(s,d); } }

    [Fact] public async Task DeltaCursorUsesMinimumGameRevisionAfterOtherGameSnapshot()
    {
        var (t, s, c, d) = Setup();
        try
        {
            t.Responses.Enqueue(new(200, "au", Page(CamelMod("a"), revision: 1)));
            await c.SyncAsync("among-us", cancellationToken: TestContext.Current.CancellationToken);
            t.Responses.Enqueue(new(200, "vh", Page(CamelMod("v", "valheim"), revision: 2)));
            await c.SyncAsync("valheim", cancellationToken: TestContext.Current.CancellationToken);
            t.Responses.Enqueue(new(200, null, $$"""{"reset":false,"revision":2,"changes":[{"op":"upsert","mod":{{CamelMod("b")}}}]}"""));
            await c.SyncAsync("among-us", cancellationToken: TestContext.Current.CancellationToken);
            Assert.Contains("since=1", t.Requests[^1].Path);
            Assert.Contains(s.GetMods("among-us"), m => m.Id == "b");
        }
        finally { Clean(s, d); }
    }

    [Fact]
    public async Task NullFileSizeInDetailsIsAccepted()
    {
        var (t, s, c, d) = Setup();
        try
        {
            // PAK-96 live gate: SusModder catalog versions may publish fileSize:null.
            var details = "{\"mod\":" + CamelMod("a") + ",\"versions\":[{\"versionNumber\":\"1.0.0\",\"fullName\":\"ns-a-1.0.0\",\"downloadUrl\":\"https://example.test/mod\",\"fileSize\":null,\"dateCreated\":\"2026-01-01T00:00:00Z\",\"dependencies\":[]}]}";
            t.Responses.Enqueue(new(200, null, details));
            var version = Assert.Single((await c.GetModAsync("a", cancellationToken: TestContext.Current.CancellationToken)).Versions);
            Assert.Null(version.FileSize);
        }
        finally { Clean(s, d); }
    }

    [Fact]
    public void VersionAvailabilityRequiresAUsableHttpsArtifact()
    {
        var legacy = new ThunderstoreVersion("1.0.0", "ns-a-1.0.0", "https://example.test/mod", 1, DateTimeOffset.UnixEpoch, []);
        Assert.True(legacy.IsAvailable);

        // A row may list artifacts that cannot be downloaded: no URL, plain http, or no
        // declared hash. The placeholder must not look installable.
        Assert.True((legacy with { Artifacts = [new ModArtifact("", "x86", ["steam"], new string('a', 64))] }).IsUnavailable);
        Assert.True((legacy with { Artifacts = [new ModArtifact("http://example.test/mod.zip", "x86", ["steam"], new string('a', 64))] }).IsUnavailable);
        Assert.True((legacy with { Artifacts = [new ModArtifact("https://example.test/mod.zip", "x86", ["steam"], null)] }).IsUnavailable);
        // PAK-126: Thunderstore publishes no sha256, so a hash-less artifact with a declared
        // size stays usable — the downloader enforces the size and the plan warns it is unverified.
        Assert.False((legacy with
        {
            Artifacts = [new ModArtifact("https://thunderstore.io/package/download/Owner/Mod/1.0.0/", null, [], null,
                5197134, "thunderstore", "Owner-Mod-1.0.0")]
        }).IsUnavailable);
        // The same shape from any other source is still refused: no hash means nothing to verify.
        Assert.True((legacy with
        {
            Artifacts = [new ModArtifact("https://example.test/mod.zip", null, [], null, 42, "github", "mod.zip")]
        }).IsUnavailable);
        // A hash-less thunderstore artifact without a size cannot be size-verified either.
        Assert.True((legacy with
        {
            Artifacts = [new ModArtifact("https://thunderstore.io/package/download/Owner/Mod/1.0.0/", null, [], null,
                null, "thunderstore", "Owner-Mod-1.0.0")]
        }).IsUnavailable);
        // One usable artifact among placeholders is enough.
        Assert.False((legacy with
        {
            Artifacts =
            [
                new ModArtifact("", "x86", ["steam"], new string('a', 64)),
                new ModArtifact("https://example.test/mod.zip", "x86", ["steam"], new string('b', 64))
            ]
        }).IsUnavailable);
        Assert.True((legacy with { Availability = "unavailable", DownloadUrl = "" }).IsUnavailable);
    }

    [Fact]
    public async Task SnapshotRequestsTheServerMaximumPageSize()
    {
        var (t, s, c, d) = Setup();
        try
        {
            // PAK-128: 150 pages of 100 tripped the per-IP limiter; the server accepts 500.
            t.Responses.Enqueue(new(200, "e", Page(CamelMod("a"))));
            await c.SyncAsync("among-us", cancellationToken: TestContext.Current.CancellationToken);
            Assert.Contains("limit=500", t.Requests[0].Path);
        }
        finally { Clean(s, d); }
    }
}
