using System.Collections.Concurrent;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Estranged.Lfs.Api;
using Estranged.Lfs.Api.Controllers;
using Estranged.Lfs.Api.Entities;
using Estranged.Lfs.Data;
using Estranged.Lfs.Data.Entities;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Infrastructure;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Xunit;

namespace Estranged.Lfs.Registry.Tests;

public sealed class PullThroughTests
{
    const string RepositoryId = "c0665461-062c-4e56-a82f-c59b6db28755";
    const string Prefix = "r/" + RepositoryId + "/";
    static readonly byte[] Content = Encoding.UTF8.GetBytes("an LFS object that only GitHub has");
    static readonly string Oid = Convert.ToHexString(SHA256.HashData(Content)).ToLowerInvariant();
    static readonly SourceToken Token = new("x-access-token", "ghs_scoped", "AppMana/game", DateTimeOffset.UtcNow.AddHours(1));

    sealed record Seen(HttpMethod Method, Uri Uri, string Body, string Authorization);

    sealed class Routes : HttpMessageHandler
    {
        public readonly ConcurrentQueue<Seen> Requests = new();
        readonly Func<HttpRequestMessage, string, Task<HttpResponseMessage>> respond;
        public Routes(Func<HttpRequestMessage, string, Task<HttpResponseMessage>> respond) => this.respond = respond;
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            var body = request.Content == null ? null : await request.Content.ReadAsStringAsync(token);
            Requests.Enqueue(new Seen(request.Method, request.RequestUri, body, request.Headers.Authorization?.ToString()));
            return await respond(request, body);
        }
        public int Count(HttpMethod method, string path) => Requests.Count(x => x.Method == method && x.Uri.AbsolutePath.EndsWith(path, StringComparison.Ordinal));
    }

    sealed class MemoryStore : IFillStore
    {
        public readonly ConcurrentDictionary<string, byte[]> Objects = new();
        public int Puts;
        public Task<bool> ExistsAsync(string key, CancellationToken token) => Task.FromResult(Objects.ContainsKey(key));
        public async Task PutAsync(string key, string path, string oid, long size, CancellationToken token)
        {
            Interlocked.Increment(ref Puts);
            Objects[key] = await File.ReadAllBytesAsync(path, token);
        }
    }

    sealed class MemoryLock : IFillLock
    {
        readonly ConcurrentDictionary<string, SemaphoreSlim> held = new();
        public async Task<IAsyncDisposable> AcquireAsync(string key, CancellationToken token)
        {
            var gate = held.GetOrAdd(key, _ => new SemaphoreSlim(1, 1));
            await gate.WaitAsync(token);
            return new Release(gate);
        }
        sealed class Release : IAsyncDisposable
        {
            readonly SemaphoreSlim gate;
            public Release(SemaphoreSlim gate) => this.gate = gate;
            public ValueTask DisposeAsync() { gate.Release(); return ValueTask.CompletedTask; }
        }
    }

    sealed class Tokens : ISourceTokens
    {
        public SourceToken Issued = Token;
        public int Calls;
        public Task<SourceToken> IssueAsync(string repositoryId, CancellationToken token)
        {
            Interlocked.Increment(ref Calls);
            return Task.FromResult(Issued);
        }
    }

    static HttpResponseMessage Json(HttpStatusCode status, object body) =>
        new(status) { Content = new StringContent(JsonSerializer.Serialize(body), Encoding.UTF8, "application/vnd.git-lfs+json") };

    static HttpResponseMessage Batch(params string[] oids) => Json(HttpStatusCode.OK, new
    {
        transfer = "basic",
        objects = oids.Select(oid => new
        {
            oid,
            size = Content.LongLength,
            actions = new { download = new { href = "https://github-cloud.githubusercontent.com/alambic/media/" + oid, header = new Dictionary<string, string> { ["Authorization"] = "RemoteAuth media-token" } } }
        })
    });

    static Routes GitHub(byte[] served = null, TaskCompletionSource release = null) => new(async (request, _) =>
    {
        if (request.Method == HttpMethod.Post) return Batch(Oid);
        if (release != null) await release.Task;
        return new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(served ?? Content) };
    });

    static PullThroughFiller Filler(Routes github, MemoryStore store, IFillLock fillLock = null, Tokens tokens = null) =>
        new(tokens ?? new Tokens(), store, fillLock ?? new MemoryLock(), new HttpClient(github), NullLogger<PullThroughFiller>.Instance);

    static RequestObject[] Wanted(long size = -1) => new[] { new RequestObject { Oid = Oid, Size = size < 0 ? Content.LongLength : size } };

    [Fact]
    public async Task ConcurrentMissesFetchTheObjectFromGitHubOnceVerifyItAndStoreIt()
    {
        var release = new TaskCompletionSource();
        var github = GitHub(release: release);
        var store = new MemoryStore();
        var filler = Filler(github, store);

        var first = filler.FillAsync(RepositoryId, Prefix, Wanted(), CancellationToken.None);
        var second = filler.FillAsync(RepositoryId, Prefix, Wanted(), CancellationToken.None);
        release.SetResult();

        Assert.Equal(200, (await first)[Oid]);
        Assert.Equal(200, (await second)[Oid]);
        Assert.Equal(1, github.Count(HttpMethod.Post, "/objects/batch"));
        Assert.Equal(1, github.Count(HttpMethod.Get, "/" + Oid));
        Assert.Equal(1, store.Puts);
        Assert.Equal(Content, store.Objects[Prefix + Oid]);
        var batch = github.Requests.Single(x => x.Method == HttpMethod.Post);
        Assert.Equal("https://github.com/AppMana/game.git/info/lfs/objects/batch", batch.Uri.ToString());
        Assert.Equal("Basic " + Convert.ToBase64String(Encoding.UTF8.GetBytes("x-access-token:ghs_scoped")), batch.Authorization);
        using var document = JsonDocument.Parse(batch.Body);
        Assert.Equal("download", document.RootElement.GetProperty("operation").GetString());
        Assert.Equal("RemoteAuth media-token", github.Requests.Single(x => x.Method == HttpMethod.Get).Authorization);
    }

    [Fact]
    public async Task AReplicaWaitingOnAnotherReplicasFillDoesNotFetchAgain()
    {
        var release = new TaskCompletionSource();
        var github = GitHub(release: release);
        var store = new MemoryStore();
        var shared = new MemoryLock();
        var one = Filler(github, store, shared).FillAsync(RepositoryId, Prefix, Wanted(), CancellationToken.None);
        while (github.Count(HttpMethod.Get, "/" + Oid) == 0) await Task.Delay(5);
        var other = Filler(github, store, shared).FillAsync(RepositoryId, Prefix, Wanted(), CancellationToken.None);
        release.SetResult();

        Assert.Equal(200, (await one)[Oid]);
        Assert.Equal(200, (await other)[Oid]);
        Assert.Equal(1, github.Count(HttpMethod.Get, "/" + Oid));
        Assert.Equal(1, store.Puts);
    }

    [Theory]
    [InlineData("tampered")]
    [InlineData("longer")]
    [InlineData("shorter")]
    public async Task AnObjectThatDoesNotMatchItsOidAndSizeIsNeverStored(string mutation)
    {
        var served = mutation switch
        {
            "tampered" => Encoding.UTF8.GetBytes("an LFS object that only GitHub hax"),
            "longer" => Content.Concat(new byte[] { 0 }).ToArray(),
            _ => Content[..^1],
        };
        var store = new MemoryStore();
        var result = await Filler(GitHub(served), store).FillAsync(RepositoryId, Prefix, Wanted(), CancellationToken.None);
        Assert.Equal(502, result[Oid]);
        Assert.Empty(store.Objects);
    }

    [Fact]
    public async Task GitHubRateLimitAsksTheClientToRetryAfterGitHubsDelay()
    {
        var limited = new Routes((_, _) =>
        {
            var response = Json((HttpStatusCode)429, new { message = "API rate limit exceeded" });
            response.Headers.RetryAfter = new System.Net.Http.Headers.RetryConditionHeaderValue(TimeSpan.FromSeconds(30));
            return Task.FromResult(response);
        });
        var error = await Assert.ThrowsAsync<UpstreamRateLimitedException>(() =>
            Filler(limited, new MemoryStore()).FillAsync(RepositoryId, Prefix, Wanted(), CancellationToken.None));
        Assert.Equal(TimeSpan.FromSeconds(30), error.RetryAfter);
    }

    [Fact]
    public async Task GitHubSecondaryRateLimitWithExhaustedQuotaWaitsUntilTheReset()
    {
        var reset = DateTimeOffset.UtcNow.AddSeconds(45).ToUnixTimeSeconds();
        var limited = new Routes((_, _) =>
        {
            var response = Json(HttpStatusCode.Forbidden, new { message = "API rate limit exceeded" });
            response.Headers.Add("X-RateLimit-Remaining", "0");
            response.Headers.Add("X-RateLimit-Reset", reset.ToString());
            return Task.FromResult(response);
        });
        var error = await Assert.ThrowsAsync<UpstreamRateLimitedException>(() =>
            Filler(limited, new MemoryStore()).FillAsync(RepositoryId, Prefix, Wanted(), CancellationToken.None));
        Assert.InRange(error.RetryAfter.TotalSeconds, 40, 46);
    }

    [Theory]
    [InlineData(509, "Bandwidth limit exceeded")]
    [InlineData(403, "This repository is over its data quota. Account responsible for LFS bandwidth should purchase more data packs to restore access.")]
    public async Task GitHubBandwidthQuotaIsAPerObject509(int status, string message)
    {
        var over = new Routes((_, _) => Task.FromResult(Json((HttpStatusCode)status, new { message })));
        var store = new MemoryStore();
        var result = await Filler(over, store).FillAsync(RepositoryId, Prefix, Wanted(), CancellationToken.None);
        Assert.Equal(509, result[Oid]);
        Assert.Empty(store.Objects);
    }

    [Fact]
    public async Task ObjectsGitHubDoesNotHaveStayMissing()
    {
        var github = new Routes((_, _) => Task.FromResult(Json(HttpStatusCode.OK, new
        {
            objects = new[] { new { oid = Oid, size = Content.LongLength, error = new { code = 404, message = "Object does not exist" } } }
        })));
        var result = await Filler(github, new MemoryStore()).FillAsync(RepositoryId, Prefix, Wanted(), CancellationToken.None);
        Assert.Equal(404, result[Oid]);
        Assert.Equal(0, github.Count(HttpMethod.Get, "/" + Oid));
    }

    [Fact]
    public async Task ARepositoryTheBrokerDoesNotServePullThroughNeverDialsGitHub()
    {
        var github = GitHub();
        var tokens = new Tokens { Issued = null };
        var result = await Filler(github, new MemoryStore(), tokens: tokens).FillAsync(RepositoryId, Prefix, Wanted(), CancellationToken.None);
        Assert.Equal(404, result[Oid]);
        Assert.Empty(github.Requests);
    }

    [Fact]
    public async Task AnObjectStoredMeanwhileIsNotFetched()
    {
        var github = GitHub();
        var store = new MemoryStore();
        store.Objects[Prefix + Oid] = Content;
        var result = await Filler(github, store).FillAsync(RepositoryId, Prefix, Wanted(), CancellationToken.None);
        Assert.Equal(200, result[Oid]);
        Assert.Empty(github.Requests);
    }

    [Fact]
    public async Task TheBrokerIsAskedOnlyForTheRepositoryWithTheGatewaysCurrentServiceAccountToken()
    {
        var directory = Directory.CreateTempSubdirectory();
        try
        {
            var tokenFile = Path.Combine(directory.FullName, "token");
            await File.WriteAllTextAsync(tokenFile, "first-pod-token");
            var broker = new Routes((_, _) => Task.FromResult(Json(HttpStatusCode.OK, new
            {
                username = "x-access-token", password = "ghs_scoped", repository = "AppMana/game",
                expiresAt = DateTimeOffset.UtcNow.AddMinutes(1).ToString("O")
            })));
            var tokens = new BrokerSourceTokens(new HttpClient(broker), "https://source-credentials.appmana.com", tokenFile);
            var issued = await tokens.IssueAsync(RepositoryId, CancellationToken.None);
            Assert.Equal(("ghs_scoped", "AppMana/game"), (issued.Password, issued.Repository));
            await File.WriteAllTextAsync(tokenFile, "second-pod-token");
            await tokens.IssueAsync(RepositoryId, CancellationToken.None);
            var calls = broker.Requests.ToArray();
            Assert.Equal(2, calls.Length);
            Assert.Equal("https://source-credentials.appmana.com/lfs-source", calls[0].Uri.ToString());
            Assert.Equal("Bearer first-pod-token", calls[0].Authorization);
            Assert.Equal("Bearer second-pod-token", calls[1].Authorization);
            Assert.Equal("{\"repositoryId\":\"" + RepositoryId + "\"}", calls[0].Body);
        }
        finally { directory.Delete(true); }
    }

    [Fact]
    public async Task ATokenIsReusedUntilShortlyBeforeItExpires()
    {
        var directory = Directory.CreateTempSubdirectory();
        try
        {
            var tokenFile = Path.Combine(directory.FullName, "token");
            await File.WriteAllTextAsync(tokenFile, "pod-token");
            var broker = new Routes((_, _) => Task.FromResult(Json(HttpStatusCode.OK, new
            {
                username = "x-access-token", password = "ghs_scoped", repository = "AppMana/game",
                expiresAt = DateTimeOffset.UtcNow.AddHours(1).ToString("O")
            })));
            var tokens = new BrokerSourceTokens(new HttpClient(broker), "https://source-credentials.appmana.com", tokenFile);
            await tokens.IssueAsync(RepositoryId, CancellationToken.None);
            await tokens.IssueAsync(RepositoryId, CancellationToken.None);
            Assert.Single(broker.Requests);
        }
        finally { directory.Delete(true); }
    }

    [Fact]
    public async Task ARefusalFromTheBrokerMeansNoPullThrough()
    {
        var directory = Directory.CreateTempSubdirectory();
        try
        {
            var tokenFile = Path.Combine(directory.FullName, "token");
            await File.WriteAllTextAsync(tokenFile, "pod-token");
            var broker = new Routes((_, _) => Task.FromResult(Json(HttpStatusCode.Forbidden, new { error = "repository access denied" })));
            var tokens = new BrokerSourceTokens(new HttpClient(broker), "https://source-credentials.appmana.com", tokenFile);
            Assert.Null(await tokens.IssueAsync(RepositoryId, CancellationToken.None));
        }
        finally { directory.Delete(true); }
    }

    sealed class Blobs : IBlobAdapter
    {
        public readonly HashSet<string> Stored = new();
        public Task<SignedBlob> UriForDownload(string oid, CancellationToken token) => Task.FromResult(Stored.Contains(oid)
            ? new SignedBlob { Uri = new Uri("https://storage.example/" + oid), Size = 34, Expiry = TimeSpan.FromMinutes(5) }
            : new SignedBlob { ErrorCode = 404, ErrorMessage = "Not Found" });
        public Task<SignedBlob> UriForUpload(string oid, long size, CancellationToken token) => throw new NotSupportedException();
    }

    sealed class Filling : IObjectFiller
    {
        readonly Blobs blobs;
        readonly Dictionary<string, int> outcomes;
        public readonly List<string[]> Calls = new();
        public Filling(Blobs blobs, Dictionary<string, int> outcomes) { this.blobs = blobs; this.outcomes = outcomes; }
        public Task<IReadOnlyDictionary<string, int>> FillAsync(IReadOnlyList<RequestObject> objects, CancellationToken token)
        {
            Calls.Add(objects.Select(x => x.Oid).ToArray());
            foreach (var item in objects.Where(x => outcomes[x.Oid] == 200)) blobs.Stored.Add(item.Oid);
            return Task.FromResult<IReadOnlyDictionary<string, int>>(objects.ToDictionary(x => x.Oid, x => outcomes[x.Oid]));
        }
    }

    [Fact]
    public async Task DownloadBatchesFillOnlyTheMissingObjectsAndReportQuotaPerObject()
    {
        var present = new string('a', 64); var fetched = new string('b', 64); var over = new string('c', 64); var absent = new string('d', 64);
        var blobs = new Blobs();
        blobs.Stored.Add(present);
        var filler = new Filling(blobs, new() { [fetched] = 200, [over] = 509, [absent] = 404 });
        var manager = new ObjectManager(blobs, filler);
        var result = (await manager.DownloadObjects(new[] { present, fetched, over, absent }.Select(x => new RequestObject { Oid = x, Size = 34 }).ToList(), CancellationToken.None)).ToArray();

        Assert.Equal(new[] { fetched, over, absent }, Assert.Single(filler.Calls));
        Assert.NotNull(result[0].Actions.Download);
        Assert.NotNull(result[1].Actions.Download);
        Assert.Equal(509, result[2].Error.Code);
        Assert.Equal(404, result[3].Error.Code);
        filler.Calls.Clear();
        await manager.DownloadObjects(new[] { new RequestObject { Oid = present, Size = 34 } }, CancellationToken.None);
        Assert.Empty(filler.Calls);
    }

    [Fact]
    public async Task AnUpstreamRateLimitIsABatch429WithItsRetryAfter()
    {
        var manager = new Mock<IObjectManager>();
        manager.Setup(x => x.DownloadObjects(It.IsAny<IList<RequestObject>>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new UpstreamRateLimitedException("GitHub LFS", TimeSpan.FromSeconds(42)));
        var http = new DefaultHttpContext();
        var controller = new ObjectsController(manager.Object, NullLogger<ObjectsController>.Instance) { ControllerContext = new ControllerContext { HttpContext = http } };
        var result = await controller.BatchAsync("r", RepositoryId, new BatchRequest { Operation = LfsOperation.Download, Objects = Wanted().ToList() });
        Assert.Equal(429, Assert.IsAssignableFrom<IStatusCodeActionResult>(result.Result).StatusCode);
        Assert.Equal("42", http.Response.Headers.RetryAfter.ToString());
    }

    sealed class Reader : IObjectStreamReader
    {
        public readonly HashSet<string> Stored = new();
        public Task<Stream> OpenReadAsync(string oid, CancellationToken token) => Stored.Contains(oid)
            ? Task.FromResult<Stream>(new MemoryStream(Content))
            : throw new FileNotFoundException("LFS object is not stored.", oid);
    }

    sealed class ReaderFilling : IObjectFiller
    {
        readonly Reader reader;
        public readonly List<RequestObject> Requested = new();
        public ReaderFilling(Reader reader) => this.reader = reader;
        public Task<IReadOnlyDictionary<string, int>> FillAsync(IReadOnlyList<RequestObject> objects, CancellationToken token)
        {
            Requested.AddRange(objects);
            foreach (var item in objects) reader.Stored.Add(item.Oid);
            return Task.FromResult<IReadOnlyDictionary<string, int>>(objects.ToDictionary(x => x.Oid, _ => 200));
        }
    }

    [Fact]
    public async Task RegistrationReadsFillAMissingObjectWithTheSizeTheManifestDeclares()
    {
        var inner = new Reader();
        var filler = new ReaderFilling(inner);
        var reader = new PullThroughObjectReader(inner, filler, new Dictionary<string, long> { [Oid] = Content.LongLength });
        await using var stream = await reader.OpenReadAsync(Oid, CancellationToken.None);
        Assert.Equal(Content.LongLength, Assert.Single(filler.Requested).Size);
        await Assert.ThrowsAsync<FileNotFoundException>(() => reader.OpenReadAsync(new string('e', 64), CancellationToken.None));
    }
}
