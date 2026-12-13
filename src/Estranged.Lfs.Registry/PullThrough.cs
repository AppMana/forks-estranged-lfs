using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;
using Estranged.Lfs.Data;
using Estranged.Lfs.Data.Entities;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;

namespace Estranged.Lfs.Registry
{
    /// <summary>A read-only GitHub credential for one repository, as the source credential broker issued it.</summary>
    public sealed record SourceToken(string Username, string Password, string Repository, DateTimeOffset ExpiresAt);

    public interface ISourceTokens
    {
        /// <summary>The repository's upstream credential, or null when the repository is not served pull-through.</summary>
        Task<SourceToken> IssueAsync(string repositoryId, CancellationToken token);
    }

    public interface IFillStore
    {
        Task<bool> ExistsAsync(string key, CancellationToken token);
        /// <summary>Stores the verified file at <paramref name="key"/>.</summary>
        Task PutAsync(string key, string path, string oid, long size, CancellationToken token);
    }

    public interface IFillLock
    {
        /// <summary>Holds <paramref name="key"/> exclusively across gateway replicas until disposed.</summary>
        Task<IAsyncDisposable> AcquireAsync(string key, CancellationToken token);
    }

    /// <summary>
    /// Asks the source credential broker for a contents:read token of the one
    /// repository the operator enrolled for pull-through. The broker checks the
    /// gateway's bound service account token and the enrollment; nothing the
    /// gateway sends besides the repository UUID is trusted.
    /// </summary>
    public sealed class BrokerSourceTokens : ISourceTokens
    {
        static readonly TimeSpan Renewal = TimeSpan.FromMinutes(5);
        readonly HttpClient http;
        readonly string url;
        readonly string tokenFile;
        readonly ConcurrentDictionary<string, SourceToken> issued = new(StringComparer.Ordinal);

        public BrokerSourceTokens(HttpClient http, string brokerUrl, string tokenFile)
        {
            this.http = http;
            url = brokerUrl.TrimEnd('/') + "/lfs-source";
            this.tokenFile = tokenFile;
        }

        sealed record Issued(
            [property: JsonPropertyName("username")] string Username,
            [property: JsonPropertyName("password")] string Password,
            [property: JsonPropertyName("repository")] string Repository,
            [property: JsonPropertyName("expiresAt")] DateTimeOffset ExpiresAt);

        public async Task<SourceToken> IssueAsync(string repositoryId, CancellationToken token)
        {
            if (issued.TryGetValue(repositoryId, out var cached) && cached.ExpiresAt - Renewal > DateTimeOffset.UtcNow)
                return cached;
            // The projected service account token rotates; read it for every request.
            var bearer = (await File.ReadAllTextAsync(tokenFile, token).ConfigureAwait(false)).Trim();
            using var request = new HttpRequestMessage(HttpMethod.Post, url)
            {
                Content = new StringContent(JsonSerializer.Serialize(new Dictionary<string, string> { ["repositoryId"] = repositoryId }), Encoding.UTF8, "application/json"),
            };
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", bearer);
            using var response = await http.SendAsync(request, token).ConfigureAwait(false);
            if (response.StatusCode == HttpStatusCode.Forbidden || response.StatusCode == HttpStatusCode.NotFound)
            {
                issued.TryRemove(repositoryId, out _);
                return null;
            }
            if (!response.IsSuccessStatusCode)
                throw new TransientUpstreamException("source credential broker", new HttpRequestException($"Source credential broker returned {(int)response.StatusCode}.", null, response.StatusCode));
            var body = await response.Content.ReadFromJsonAsync<Issued>(token).ConfigureAwait(false);
            if (body == null || string.IsNullOrEmpty(body.Password) || string.IsNullOrEmpty(body.Repository) || body.Repository.Count(c => c == '/') != 1)
                throw new TransientUpstreamException("source credential broker", new InvalidDataException("Source credential broker returned an invalid credential."));
            var result = new SourceToken(body.Username, body.Password, body.Repository, body.ExpiresAt);
            issued[repositoryId] = result;
            return result;
        }
    }

    /// <summary>A session-level PostgreSQL advisory lock per key, on a connection of its own.</summary>
    public sealed class PostgresFillLock : IFillLock
    {
        readonly string connectionString;
        public PostgresFillLock(string connectionString) => this.connectionString = connectionString;

        public async Task<IAsyncDisposable> AcquireAsync(string key, CancellationToken token)
        {
            var connection = new NpgsqlConnection(connectionString);
            try
            {
                await connection.OpenAsync(token).ConfigureAwait(false);
                await using (var command = new NpgsqlCommand("SELECT pg_advisory_lock(hashtextextended(@key, 624198502))", connection))
                {
                    command.Parameters.AddWithValue("key", key);
                    command.CommandTimeout = 0;
                    await command.ExecuteNonQueryAsync(token).ConfigureAwait(false);
                }
                return new Held(connection, key);
            }
            catch
            {
                await connection.DisposeAsync().ConfigureAwait(false);
                throw;
            }
        }

        sealed class Held : IAsyncDisposable
        {
            readonly NpgsqlConnection connection;
            readonly string key;
            public Held(NpgsqlConnection connection, string key) { this.connection = connection; this.key = key; }
            public async ValueTask DisposeAsync()
            {
                try
                {
                    await using var command = new NpgsqlCommand("SELECT pg_advisory_unlock(hashtextextended(@key, 624198502))", connection);
                    command.Parameters.AddWithValue("key", key);
                    await command.ExecuteNonQueryAsync().ConfigureAwait(false);
                }
                finally
                {
                    // Closing the session releases the lock even if unlocking failed.
                    await connection.DisposeAsync().ConfigureAwait(false);
                }
            }
        }
    }

    /// <summary>
    /// Fetches objects a repository's storage lacks from GitHub's LFS endpoint,
    /// read-only. Every object is fetched at most once at a time: concurrent
    /// requests in this process share one fetch, and other replicas wait on an
    /// advisory lock and then find the object stored. An object is stored only
    /// after its SHA-256 and size match its OID; clients never see partial or
    /// unverified content. Fetches outlive the request that started them, so a
    /// client retrying after its batch budget finds the object stored.
    /// </summary>
    public sealed class PullThroughFiller
    {
        public static readonly ActivitySource Telemetry = new("Estranged.Lfs.PullThrough");
        const string Upstream = "GitHub LFS";
        const int MaxConcurrentDownloads = 4;
        const int MaxBatchObjects = 100;
        static readonly TimeSpan DefaultRetryAfter = TimeSpan.FromSeconds(60);

        readonly ISourceTokens tokens;
        readonly IFillStore store;
        readonly IFillLock fillLock;
        readonly HttpClient github;
        readonly ILogger logger;
        readonly string tempDirectory;
        readonly TimeSpan fillTimeout;
        readonly ConcurrentDictionary<string, Task<int>> inFlight = new(StringComparer.Ordinal);

        public PullThroughFiller(ISourceTokens tokens, IFillStore store, IFillLock fillLock, HttpClient github,
            ILogger<PullThroughFiller> logger = null, string tempDirectory = null, TimeSpan? fillTimeout = null)
        {
            this.tokens = tokens;
            this.store = store;
            this.fillLock = fillLock;
            this.github = github;
            this.logger = (ILogger)logger ?? NullLogger.Instance;
            this.tempDirectory = tempDirectory ?? Path.GetTempPath();
            this.fillTimeout = fillTimeout ?? TimeSpan.FromMinutes(30);
        }

        public async Task<IReadOnlyDictionary<string, int>> FillAsync(string repositoryId, string storagePrefix, IReadOnlyList<RequestObject> objects, CancellationToken wait)
        {
            if (!RepositoryGrant.IsRepositoryId(repositoryId) || !RepositoryGrant.IsStoragePrefix(storagePrefix))
                throw new ArgumentException("A repository UUID and its storage prefix are required.");
            var wanted = objects.GroupBy(x => x.Oid, StringComparer.Ordinal).Select(x => x.First()).ToList();
            foreach (var item in wanted)
                if (item.Oid == null || item.Oid.Length != 64 || item.Oid.Any(c => !(c >= '0' && c <= '9' || c >= 'a' && c <= 'f')) || item.Size < 0)
                    throw new ArgumentException("LFS OID must be a lowercase SHA-256 digest with a size.");

            var pending = new Dictionary<string, Task<int>>(StringComparer.Ordinal);
            var started = new List<(RequestObject Item, TaskCompletionSource<int> Outcome)>();
            foreach (var item in wanted)
            {
                var key = repositoryId + "/" + item.Oid;
                var outcome = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
                var current = inFlight.GetOrAdd(key, outcome.Task);
                if (ReferenceEquals(current, outcome.Task))
                {
                    started.Add((item, outcome));
                    _ = outcome.Task.ContinueWith(_ => inFlight.TryRemove(new KeyValuePair<string, Task<int>>(key, outcome.Task)), TaskScheduler.Default);
                }
                pending[item.Oid] = current;
            }
            if (started.Count > 0)
                _ = Task.Run(() => FetchAsync(repositoryId, storagePrefix, started));

            var results = new Dictionary<string, int>(StringComparer.Ordinal);
            foreach (var (oid, task) in pending)
                results[oid] = await task.WaitAsync(wait).ConfigureAwait(false);
            return results;
        }

        async Task FetchAsync(string repositoryId, string storagePrefix, List<(RequestObject Item, TaskCompletionSource<int> Outcome)> work)
        {
            using var activity = Telemetry.StartActivity("lfs.pull_through.fill");
            activity?.SetTag("lfs.repository.id", repositoryId);
            activity?.SetTag("lfs.objects", work.Count);
            activity?.SetTag("appmana.sampling.reason", "network_trace");
            using var timeout = new CancellationTokenSource(fillTimeout);
            try
            {
                var unstored = new List<(RequestObject Item, TaskCompletionSource<int> Outcome)>();
                foreach (var entry in work)
                {
                    if (await store.ExistsAsync(storagePrefix + entry.Item.Oid, timeout.Token).ConfigureAwait(false)) entry.Outcome.TrySetResult(200);
                    else unstored.Add(entry);
                }
                if (unstored.Count == 0) return;
                var credential = await tokens.IssueAsync(repositoryId, timeout.Token).ConfigureAwait(false);
                if (credential == null)
                {
                    activity?.SetTag("lfs.pull_through.enrolled", false);
                    foreach (var entry in unstored) entry.Outcome.TrySetResult(404);
                    return;
                }
                activity?.SetTag("lfs.pull_through.upstream", credential.Repository);
                using var downloads = new SemaphoreSlim(MaxConcurrentDownloads);
                var tasks = new List<Task>();
                foreach (var chunk in unstored.Chunk(MaxBatchObjects))
                {
                    var located = await LocateAsync(credential, chunk.Select(x => x.Item).ToList(), timeout.Token).ConfigureAwait(false);
                    foreach (var entry in chunk)
                    {
                        if (!located.TryGetValue(entry.Item.Oid, out var action) || action.Status != 200)
                        {
                            entry.Outcome.TrySetResult(action?.Status ?? 404);
                            continue;
                        }
                        tasks.Add(Task.Run(async () =>
                        {
                            await downloads.WaitAsync(timeout.Token).ConfigureAwait(false);
                            try { entry.Outcome.TrySetResult(await StoreAsync(repositoryId, storagePrefix, entry.Item, action, timeout.Token).ConfigureAwait(false)); }
                            catch (Exception exception) { entry.Outcome.TrySetException(exception); }
                            finally { downloads.Release(); }
                        }));
                    }
                }
                await Task.WhenAll(tasks).ConfigureAwait(false);
            }
            catch (Exception exception)
            {
                activity?.SetStatus(ActivityStatusCode.Error, exception.GetType().Name);
                if (exception is not UpstreamRateLimitedException)
                    logger.LogWarning(exception, "Pull-through of {ObjectCount} objects for repository {RepositoryId} failed", work.Count, repositoryId);
                var failure = exception is UpstreamRateLimitedException || exception is TransientUpstreamException
                    ? exception
                    : new TransientUpstreamException(Upstream, exception);
                foreach (var entry in work) entry.Outcome.TrySetException(failure);
            }
        }

        sealed record Located(int Status, string Href, IReadOnlyDictionary<string, string> Headers);

        sealed class BatchObject
        {
            [JsonPropertyName("oid")] public string Oid { get; set; }
            [JsonPropertyName("size")] public long Size { get; set; }
            [JsonPropertyName("actions")] public BatchActions Actions { get; set; }
            [JsonPropertyName("error")] public BatchError Error { get; set; }
        }
        sealed class BatchActions { [JsonPropertyName("download")] public BatchAction Download { get; set; } }
        sealed class BatchAction
        {
            [JsonPropertyName("href")] public string Href { get; set; }
            [JsonPropertyName("header")] public Dictionary<string, string> Header { get; set; }
        }
        sealed class BatchError { [JsonPropertyName("code")] public int Code { get; set; } }
        sealed class BatchResult { [JsonPropertyName("objects")] public List<BatchObject> Objects { get; set; } }

        async Task<Dictionary<string, Located>> LocateAsync(SourceToken credential, IReadOnlyList<RequestObject> objects, CancellationToken token)
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, $"https://github.com/{credential.Repository}.git/info/lfs/objects/batch")
            {
                Content = new StringContent(JsonSerializer.Serialize(new
                {
                    operation = "download",
                    transfers = new[] { "basic" },
                    objects = objects.Select(x => new { oid = x.Oid, size = x.Size }),
                }), Encoding.UTF8, "application/vnd.git-lfs+json"),
            };
            request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/vnd.git-lfs+json"));
            request.Headers.Authorization = new AuthenticationHeaderValue("Basic",
                Convert.ToBase64String(Encoding.UTF8.GetBytes(credential.Username + ":" + credential.Password)));
            using var response = await github.SendAsync(request, token).ConfigureAwait(false);
            var body = await response.Content.ReadAsStringAsync(token).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
            {
                int status = Classify(response, body);
                logger.LogWarning("GitHub LFS batch for {Repository} returned {Status}", credential.Repository, (int)response.StatusCode);
                return objects.ToDictionary(x => x.Oid, _ => new Located(status, null, null), StringComparer.Ordinal);
            }
            var result = JsonSerializer.Deserialize<BatchResult>(body) ?? new BatchResult();
            var located = new Dictionary<string, Located>(StringComparer.Ordinal);
            foreach (var item in result.Objects ?? new List<BatchObject>())
            {
                if (item?.Oid == null || !objects.Any(x => x.Oid == item.Oid)) continue;
                if (item.Error != null) located[item.Oid] = new Located(item.Error.Code == 509 ? 509 : 404, null, null);
                else if (Uri.TryCreate(item.Actions?.Download?.Href, UriKind.Absolute, out var href) && href.Scheme == Uri.UriSchemeHttps)
                    located[item.Oid] = new Located(200, href.ToString(), item.Actions.Download.Header ?? new Dictionary<string, string>());
            }
            return located;
        }

        /// <summary>
        /// The per-object status of a failed GitHub response, or an exception
        /// when the whole batch should be retried.
        /// </summary>
        static int Classify(HttpResponseMessage response, string body)
        {
            int status = (int)response.StatusCode;
            bool exhausted = response.Headers.TryGetValues("X-RateLimit-Remaining", out var remaining) && remaining.FirstOrDefault() == "0";
            if (status == 429 || status == 403 && (exhausted || response.Headers.RetryAfter != null))
                throw new UpstreamRateLimitedException(Upstream, RetryAfter(response));
            if (status == 509 || status == 403 && body.Contains("quota", StringComparison.OrdinalIgnoreCase))
                return 509;
            if (status >= 500)
                throw new TransientUpstreamException(Upstream, new HttpRequestException($"GitHub LFS returned {status}.", null, response.StatusCode));
            return 404;
        }

        static TimeSpan RetryAfter(HttpResponseMessage response)
        {
            var header = response.Headers.RetryAfter;
            if (header?.Delta is TimeSpan delta) return delta;
            if (header?.Date is DateTimeOffset date) return Positive(date - DateTimeOffset.UtcNow);
            if (response.Headers.TryGetValues("X-RateLimit-Reset", out var values) &&
                long.TryParse(values.FirstOrDefault(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var reset))
                return Positive(DateTimeOffset.FromUnixTimeSeconds(reset) - DateTimeOffset.UtcNow);
            return DefaultRetryAfter;
        }

        static TimeSpan Positive(TimeSpan value) => value > TimeSpan.FromSeconds(1) ? TimeSpan.FromSeconds(Math.Ceiling(value.TotalSeconds)) : TimeSpan.FromSeconds(1);

        async Task<int> StoreAsync(string repositoryId, string storagePrefix, RequestObject item, Located action, CancellationToken token)
        {
            using var activity = Telemetry.StartActivity("lfs.pull_through.object");
            activity?.SetTag("lfs.repository.id", repositoryId);
            activity?.SetTag("lfs.oid", item.Oid);
            activity?.SetTag("lfs.size", item.Size);
            var key = storagePrefix + item.Oid;
            await using var held = await fillLock.AcquireAsync("lfs-fill:" + key, token).ConfigureAwait(false);
            // Another replica may have stored it while this one waited.
            if (await store.ExistsAsync(key, token).ConfigureAwait(false))
            {
                activity?.SetTag("lfs.pull_through.outcome", "stored-elsewhere");
                return 200;
            }
            var path = Path.Combine(tempDirectory, "lfs-fill-" + Guid.NewGuid().ToString("N"));
            try
            {
                using (var request = new HttpRequestMessage(HttpMethod.Get, action.Href))
                {
                    foreach (var (name, value) in action.Headers) request.Headers.TryAddWithoutValidation(name, value);
                    using var response = await github.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, token).ConfigureAwait(false);
                    if (!response.IsSuccessStatusCode)
                    {
                        var status = Classify(response, await response.Content.ReadAsStringAsync(token).ConfigureAwait(false));
                        activity?.SetTag("lfs.pull_through.outcome", "upstream-" + status);
                        return status;
                    }
                    await using var source = await response.Content.ReadAsStreamAsync(token).ConfigureAwait(false);
                    await using var file = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None, 1 << 16, FileOptions.Asynchronous);
                    using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
                    var buffer = new byte[1 << 16];
                    long total = 0;
                    int read;
                    while ((read = await source.ReadAsync(buffer, token).ConfigureAwait(false)) > 0)
                    {
                        total += read;
                        if (total > item.Size) break;
                        hash.AppendData(buffer, 0, read);
                        await file.WriteAsync(buffer.AsMemory(0, read), token).ConfigureAwait(false);
                    }
                    if (total != item.Size || Convert.ToHexString(hash.GetHashAndReset()).ToLowerInvariant() != item.Oid)
                    {
                        logger.LogError("GitHub LFS served {Bytes} bytes for object {Oid} of {Size} bytes in repository {RepositoryId} that do not match it",
                            total, item.Oid, item.Size, repositoryId);
                        activity?.SetTag("lfs.pull_through.outcome", "mismatch");
                        return 502;
                    }
                }
                await store.PutAsync(key, path, item.Oid, item.Size, token).ConfigureAwait(false);
                activity?.SetTag("lfs.pull_through.outcome", "fetched");
                return 200;
            }
            finally
            {
                File.Delete(path);
            }
        }
    }

    /// <summary>
    /// The request's authenticated repository bound to the process-wide filler.
    /// The grant is read when filling: MVC constructs the controller before its
    /// authentication filter populates it.
    /// </summary>
    public sealed class RepositoryObjectFiller : IObjectFiller
    {
        readonly PullThroughFiller filler;
        readonly string repositoryId;
        readonly RepositoryGrant grant;

        public RepositoryObjectFiller(PullThroughFiller filler, string repositoryId, RepositoryGrant grant)
        {
            this.filler = filler;
            this.repositoryId = repositoryId;
            this.grant = grant;
        }

        public Task<IReadOnlyDictionary<string, int>> FillAsync(IReadOnlyList<RequestObject> objects, CancellationToken token)
        {
            if (grant.RepositoryId != repositoryId || !RepositoryGrant.IsStoragePrefix(grant.StoragePrefix))
                throw new UnauthorizedAccessException("No authenticated grant for this repository.");
            return filler.FillAsync(repositoryId, grant.StoragePrefix, objects, token);
        }
    }

    /// <summary>
    /// Reads objects for source image registration, filling any the storage
    /// lacks with the size the manifest declares for it.
    /// </summary>
    public sealed class PullThroughObjectReader : IObjectStreamReader, IDisposable
    {
        readonly IObjectStreamReader inner;
        readonly IObjectFiller filler;
        readonly IReadOnlyDictionary<string, long> sizes;

        public PullThroughObjectReader(IObjectStreamReader inner, IObjectFiller filler, IReadOnlyDictionary<string, long> sizes)
        {
            this.inner = inner;
            this.filler = filler;
            this.sizes = sizes;
        }

        public async Task<Stream> OpenReadAsync(string oid, CancellationToken token)
        {
            try
            {
                return await inner.OpenReadAsync(oid, token).ConfigureAwait(false);
            }
            catch (FileNotFoundException) when (sizes.TryGetValue(oid, out var size))
            {
                var outcome = await filler.FillAsync(new[] { new RequestObject { Oid = oid, Size = size } }, token).ConfigureAwait(false);
                if (!outcome.TryGetValue(oid, out var status) || status != 200)
                    throw;
                return await inner.OpenReadAsync(oid, token).ConfigureAwait(false);
            }
        }

        public void Dispose() => (inner as IDisposable)?.Dispose();
    }
}
