// Minimal ASP.NET Core host for Estranged.Lfs Git LFS server, intended
// to run as a container in-cluster as a drop-in replacement for the
// alanedwardes/Estranged.Lfs Lambda. The configuration surface is the
// same env-var schema as the Lambda's Startup.cs (LFS_BUCKET,
// LFS_USERNAME, LFS_PASSWORD, GITHUB_*, BITBUCKET_*, S3_ACCELERATION,
// LFS_AZUREBLOB_*) plus AWS_ENDPOINT_URL_S3 / AWS_REGION /
// AWS_ACCESS_KEY_ID / AWS_SECRET_ACCESS_KEY for SeaweedFS targeting.
using Npgsql;
using OpenTelemetry.Resources;
using OpenTelemetry.Trace;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Text.Json;
using System.Threading.Tasks;
using System.Xml.Linq;
using Amazon;
using Amazon.Runtime;
using Amazon.S3;
using Estranged.Lfs.Adapter.Azure.Blob;
using Estranged.Lfs.Adapter.S3;
using Estranged.Lfs.Api;
using Estranged.Lfs.Authenticator.BitBucket;
using Estranged.Lfs.Authenticator.GitHub;
using Estranged.Lfs.Authenticator.Keycloak;
using Estranged.Lfs.Data;
using Estranged.Lfs.Registry;
using Microsoft.EntityFrameworkCore;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

// Configured before any client exists: SDK loggers capture their listeners
// when first created. Records reach the JSON log once the host is built.
var awsSdkLog = AwsSdkLogging.Configure();

if (args.Contains("--migrate"))
{
    await using var db = new RepositoryDbContextFactory().CreateDbContext(Array.Empty<string>());
    await db.Database.MigrateAsync();
    var importIndex = Array.IndexOf(args, "--import-repositories");
    if (importIndex >= 0)
        await RepositoryCatalog.Import(db, RepositoryCatalog.Parse(await File.ReadAllTextAsync(args[importIndex + 1])), default);
    if (args.Contains("--grant-runtime-role"))
    {
        await db.Database.ExecuteSqlRawAsync("GRANT USAGE ON SCHEMA public TO lfs_app; GRANT SELECT, INSERT, UPDATE, DELETE ON ALL TABLES IN SCHEMA public TO lfs_app; GRANT USAGE, SELECT ON ALL SEQUENCES IN SCHEMA public TO lfs_app;");
    }
    return;
}
var builder = WebApplication.CreateBuilder(args);
LoggingSetup.Configure(builder.Logging);
// --- env-var configuration (matches the Lambda host's Startup.cs) ---
var cfg = builder.Configuration;
bool registryEnabled = !string.IsNullOrWhiteSpace(cfg["LFS_DB_HOST"]) || !string.IsNullOrWhiteSpace(cfg["LFS_DATABASE_URL"]);
if (registryEnabled) RegistryHosting.Configure(builder.Services, cfg);
string lfsBucket   = cfg["LFS_BUCKET"];
string lfsUser     = cfg["LFS_USERNAME"];
string lfsPass     = cfg["LFS_PASSWORD"];
string ghOrg       = cfg["GITHUB_ORGANISATION"];
string ghRepo      = cfg["GITHUB_REPOSITORY"];
string bbWs        = cfg["BITBUCKET_WORKSPACE"];
string bbRepo      = cfg["BITBUCKET_REPOSITORY"];
string kcRealmUrl  = cfg["KEYCLOAK_REALM_URL"];
string kcRole      = cfg["KEYCLOAK_ROLE"] ?? "lfs";
string kcPrefix    = cfg["KEYCLOAK_CLIENT_PREFIX"] ?? "git-lfs-";
string kcAssertion = cfg["KEYCLOAK_ASSERTION_USERNAME"] ?? "assertion";
bool   s3Accel     = bool.Parse(cfg["S3_ACCELERATION"] ?? "false");
string azConn      = cfg["LFS_AZUREBLOB_CONNECTIONSTRING"];
string azContainer = cfg["LFS_AZUREBLOB_CONTAINERNAME"];
string s3Endpoint  = cfg["AWS_ENDPOINT_URL_S3"];     // SeaweedFS S3 endpoint, optional
string stsEndpoint = cfg["AWS_ENDPOINT_URL_STS"];    // SeaweedFS STS endpoint, optional
string webIdentityTokenFile = cfg["AWS_WEB_IDENTITY_TOKEN_FILE"];
string roleArn = cfg["AWS_ROLE_ARN"];
string roleSessionName = cfg["AWS_ROLE_SESSION_NAME"] ?? "estranged-lfs";
string fallbackBucket = cfg["LFS_FALLBACK_BUCKET"];  // old AWS LFS bucket, optional read-through only
string fallbackRegion = cfg["LFS_FALLBACK_AWS_REGION"] ?? cfg["AWS_REGION"] ?? cfg["AWS_DEFAULT_REGION"];
string fallbackAk     = cfg["LFS_FALLBACK_AWS_ACCESS_KEY_ID"];
string fallbackSk     = cfg["LFS_FALLBACK_AWS_SECRET_ACCESS_KEY"];
string fallbackEndpoint = cfg["LFS_FALLBACK_AWS_ENDPOINT_URL_S3"];
string fallbacksJson = cfg["LFS_FALLBACKS_JSON"];
string sharedKeyPrefix = cfg["LFS_SHARED_KEY_PREFIX"] ?? "objects/";
bool deduplicateUploads = bool.Parse(cfg["LFS_DEDUPLICATE_UPLOADS"] ?? "true");

bool isS3        = !string.IsNullOrWhiteSpace(lfsBucket);
bool isAzure     = !string.IsNullOrWhiteSpace(azConn);
bool isDictAuth  = !string.IsNullOrWhiteSpace(lfsUser) && !string.IsNullOrWhiteSpace(lfsPass);
bool isGhAuth    = !string.IsNullOrWhiteSpace(ghOrg)   && !string.IsNullOrWhiteSpace(ghRepo);
bool isBbAuth    = !string.IsNullOrWhiteSpace(bbWs)    && !string.IsNullOrWhiteSpace(bbRepo);
bool isKcAuth    = !string.IsNullOrWhiteSpace(kcRealmUrl);

if (new[] { isDictAuth, isGhAuth, isBbAuth, isKcAuth }.Count(x => x) != 1)
    throw new InvalidOperationException(
        "Set exactly one auth backend: LFS_USERNAME+LFS_PASSWORD, " +
        "GITHUB_ORGANISATION+GITHUB_REPOSITORY, BITBUCKET_WORKSPACE+BITBUCKET_REPOSITORY, " +
        "or KEYCLOAK_REALM_URL.");

var services = builder.Services;

static AmazonS3Client CreateS3Client(string endpoint, string region, string accessKey, string secretKey, bool accelerate, string stsEndpoint = null, string roleArn = null, string roleSessionName = null, string webIdentityTokenFile = null)
{
    var s3Config = S3ClientDefaults.Apply(new AmazonS3Config { UseAccelerateEndpoint = accelerate });
    if (!string.IsNullOrWhiteSpace(region))
        s3Config.RegionEndpoint = RegionEndpoint.GetBySystemName(region);
    if (!string.IsNullOrWhiteSpace(endpoint))
    {
        s3Config.ServiceURL = endpoint;
        s3Config.ForcePathStyle = true;
    }
    if (!string.IsNullOrWhiteSpace(accessKey) && !string.IsNullOrWhiteSpace(secretKey))
        return new AmazonS3Client(new BasicAWSCredentials(accessKey, secretKey), s3Config);
    if (!string.IsNullOrWhiteSpace(stsEndpoint) && !string.IsNullOrWhiteSpace(roleArn) && !string.IsNullOrWhiteSpace(webIdentityTokenFile))
        return new AmazonS3Client(new WebIdentityStsCredentials(stsEndpoint, roleArn, roleSessionName ?? "estranged-lfs", webIdentityTokenFile), s3Config);
    return new AmazonS3Client(s3Config);
}

if (!string.IsNullOrEmpty(cfg["LFS_HARBOR_GIT_REPOSITORIES"]) || !string.IsNullOrEmpty(cfg["LFS_HARBOR_BUILD_CONTROLLER_SUBJECT"]))
{
    var bindings = JsonSerializer.Deserialize<Dictionary<Guid, string>>(cfg["LFS_HARBOR_GIT_REPOSITORIES"] ?? "{}");
    var endpoint = cfg["LFS_HARBOR_S3_ENDPOINT"];
    if (!Uri.TryCreate(endpoint, UriKind.Absolute, out var uri) || uri.Scheme != "https" ||
        string.IsNullOrEmpty(cfg["LFS_HARBOR_S3_ACCESS_KEY"]) || string.IsNullOrEmpty(cfg["LFS_HARBOR_S3_SECRET_KEY"]))
        throw new InvalidOperationException("Harbor source delivery requires an HTTPS endpoint reachable by workers and a read-only storage credential.");
    Principal buildController = null;
    if (!string.IsNullOrEmpty(cfg["LFS_HARBOR_BUILD_CONTROLLER_SUBJECT"]))
    {
        buildController = new Principal(cfg["LFS_HARBOR_BUILD_CONTROLLER_ISSUER"], cfg["LFS_HARBOR_BUILD_CONTROLLER_SUBJECT"]);
        buildController.Validate();
    }
    services.AddKeyedSingleton<IAmazonS3>("harbor-source", (_, _) => CreateS3Client(endpoint, cfg["AWS_REGION"] ?? "us-east-1",
        cfg["LFS_HARBOR_S3_ACCESS_KEY"], cfg["LFS_HARBOR_S3_SECRET_KEY"], false));
    services.AddScoped(sp => new HarborGitLayers(sp.GetRequiredKeyedService<IAmazonS3>("harbor-source"),
        cfg["LFS_HARBOR_S3_BUCKET"] ?? "harbor-registry", bindings, sp.GetRequiredService<RepositoryDbContext>(), buildController));
}
if      (isDictAuth) services.AddLfsDictionaryAuthenticator(new Dictionary<string, string> { { lfsUser, lfsPass } });
else if (isGhAuth)   services.AddLfsGitHubAuthenticator(new GitHubAuthenticatorConfig    { Organisation = ghOrg, Repository = ghRepo });
else if (isBbAuth)   services.AddLfsBitBucketAuthenticator(new BitBucketAuthenticatorConfig { Workspace = bbWs, Repository = bbRepo });
else if (isKcAuth)   services.AddLfsKeycloakAuthenticator(new KeycloakAuthenticatorConfig { RealmUrl = kcRealmUrl, RequiredRole = kcRole, ClientPrefix = kcPrefix, AssertionUsername = kcAssertion });

if (isS3)
{
    string awsRegion = cfg["AWS_REGION"] ?? cfg["AWS_DEFAULT_REGION"];
    // Force env-var creds when AWS_ACCESS_KEY_ID is present. The .NET
    // SDK's default chain prefers ~/.aws/credentials over env vars, so
    // without this a stale local profile would silently override the
    // pod's mounted Secret.
    string awsAk = cfg["AWS_ACCESS_KEY_ID"];
    string awsSk = cfg["AWS_SECRET_ACCESS_KEY"];
    AmazonS3Client s3Client = CreateS3Client(s3Endpoint, awsRegion, awsAk, awsSk, s3Accel, stsEndpoint, roleArn, roleSessionName, webIdentityTokenFile);
    services.AddSingleton<IAmazonS3>(s3Client);
    services.AddSingleton<ISharedObjectPopulator>(sp => new SharedObjectPopulator(s3Client, sp.GetRequiredService<ILogger<SharedObjectPopulator>>()));
    if (!string.IsNullOrWhiteSpace(fallbackBucket) &&
        !string.IsNullOrWhiteSpace(fallbackAk) &&
        !string.IsNullOrWhiteSpace(fallbackSk))
    {
        services.AddSingleton<IEnumerable<FallbackS3>>(new[]
        {
            new FallbackS3(
            CreateS3Client(fallbackEndpoint, fallbackRegion, fallbackAk, fallbackSk, false),
            new S3BlobAdapterConfig { Bucket = fallbackBucket, KeyPrefix = "" })
        });
    }
    else if (!string.IsNullOrWhiteSpace(fallbacksJson))
    {
        var fallbackDefs = JsonSerializer.Deserialize<List<S3FallbackConfig>>(fallbacksJson, new JsonSerializerOptions { PropertyNameCaseInsensitive = true }) ?? new();
        services.AddSingleton<IEnumerable<FallbackS3>>(fallbackDefs
            .Where(x => !string.IsNullOrWhiteSpace(x.Bucket) && !string.IsNullOrWhiteSpace(x.AccessKeyId) && !string.IsNullOrWhiteSpace(x.SecretAccessKey))
            .Select(x => new FallbackS3(
                CreateS3Client(x.EndpointUrl, x.Region ?? fallbackRegion, x.AccessKeyId, x.SecretAccessKey, false),
                new S3BlobAdapterConfig { Bucket = x.Bucket, KeyPrefix = x.KeyPrefix ?? "" }))
            .ToList());
    }
    services.AddHttpContextAccessor();
    services.AddScoped<Func<string, IObjectStreamReader>>(sp => repositoryId =>
    {
        if (!registryEnabled) throw new InvalidOperationException("UUID repository service is not configured.");
        var rootS3 = sp.GetRequiredService<IAmazonS3>();
        var populator = sp.GetRequiredService<ISharedObjectPopulator>();
        return new RepositoryScopedS3BlobAdapter(sp.GetRequiredService<RepositoryGrant>(),
            repositoryId, lfsBucket, s3Endpoint, stsEndpoint,
            sp.GetRequiredService<HttpClient>(), rootS3, sharedKeyPrefix, deduplicateUploads, populator,
            logger: sp.GetRequiredService<ILogger<RepositoryScopedS3BlobAdapter>>());
    });
    string pullThroughBroker = cfg["LFS_PULL_THROUGH_BROKER_URL"];
    if (registryEnabled && !string.IsNullOrWhiteSpace(pullThroughBroker))
    {
        services.AddSingleton(sp => new PullThroughFiller(
            new BrokerSourceTokens(new HttpClient { Timeout = TimeSpan.FromSeconds(15) }, pullThroughBroker,
                cfg["LFS_PULL_THROUGH_TOKEN_FILE"] ?? "/var/run/secrets/kubernetes.io/serviceaccount/token"),
            new S3FillStore(sp.GetRequiredService<IAmazonS3>(), lfsBucket),
            new PostgresFillLock(RepositoryDbContextFactory.ConnectionString()),
            new HttpClient { Timeout = System.Threading.Timeout.InfiniteTimeSpan },
            sp.GetRequiredService<ILogger<PullThroughFiller>>(),
            cfg["LFS_PULL_THROUGH_TEMP"]));
        services.AddScoped<Func<string, IObjectFiller>>(sp => repositoryId =>
            new RepositoryObjectFiller(sp.GetRequiredService<PullThroughFiller>(), repositoryId, sp.GetRequiredService<RepositoryGrant>()));
        // Only UUID routes fill: the legacy routes have no upstream enrollment.
        services.AddScoped<IObjectFiller>(sp =>
        {
            var http = sp.GetRequiredService<IHttpContextAccessor>().HttpContext;
            return http?.Request.RouteValues["org"]?.ToString() == "r"
                ? sp.GetRequiredService<Func<string, IObjectFiller>>()(http.Request.RouteValues["repo"]?.ToString())
                : null;
        });
    }
    services.AddScoped<IBlobAdapter>(sp =>
    {
        var http = sp.GetRequiredService<IHttpContextAccessor>().HttpContext;
        var rootS3 = sp.GetRequiredService<IAmazonS3>();
        var populator = sp.GetRequiredService<ISharedObjectPopulator>();
        if (http?.Request.RouteValues["org"]?.ToString() == "r")
        {
            if (!registryEnabled) throw new InvalidOperationException("UUID repository service is not configured.");
            return new RepositoryScopedS3BlobAdapter(sp.GetRequiredService<RepositoryGrant>(),
                http.Request.RouteValues["repo"]?.ToString(), lfsBucket, s3Endpoint, stsEndpoint,
                sp.GetRequiredService<HttpClient>(), rootS3, sharedKeyPrefix, deduplicateUploads, populator,
                logger: sp.GetRequiredService<ILogger<RepositoryScopedS3BlobAdapter>>());
        }
        string routePrefix = RouteObjectKeyPrefix(http);
        IBlobAdapter primary = new S3BlobAdapter(rootS3, new S3BlobAdapterConfig
        {
            Bucket = lfsBucket,
            KeyPrefix = routePrefix,
            SharedKeyPrefix = sharedKeyPrefix,
            DeduplicateUploads = deduplicateUploads
        }, populator: populator);
        var fallbacks = new List<IBlobAdapter>();
        fallbacks.AddRange(sp.GetService<IEnumerable<FallbackS3>>()?
            .Select(x => new S3BlobAdapter(x.Client, new S3BlobAdapterConfig
            {
                Bucket = x.Config.Bucket,
                KeyPrefix = $"{x.Config.KeyPrefix ?? ""}{routePrefix}"
            }))
            .ToList() ?? new List<S3BlobAdapter>());
        return fallbacks.Count == 0 ? primary : new FallbackBlobAdapter(primary, fallbacks);
    });
}
else if (isAzure)
{
    services.AddLfsAzureBlobAdapter(new AzureBlobAdapterConfig
    {
        ConnectionString = azConn,
        ContainerName    = azContainer
    });
}
else throw new InvalidOperationException("Set LFS_BUCKET (S3) or LFS_AZUREBLOB_CONNECTIONSTRING (Azure).");

services.AddLfsApi();

var otlpEndpoint = cfg["OTEL_EXPORTER_OTLP_ENDPOINT"];
var otelServiceName = cfg["OTEL_SERVICE_NAME"] ?? "estranged-lfs";
services.AddOpenTelemetry()
    .ConfigureResource(r => r.AddService(otelServiceName))
    .WithTracing(tracing =>
    {
        tracing
            .AddSource(OciSourceService.Telemetry.Name)
            .AddSource(PullThroughFiller.Telemetry.Name)
            .AddAspNetCoreInstrumentation(opts =>
            {
                opts.Filter = ctx => ctx.Request.Path != "/healthz" && ctx.Request.Path != "/readyz";
                opts.EnrichWithHttpRequest = (activity, req) =>
                {
                    activity.SetTag("appmana.sampling.reason", "network_trace");
                };
            })
            .AddHttpClientInstrumentation()
            .AddNpgsql();
        if (!string.IsNullOrWhiteSpace(otlpEndpoint))
        {
            tracing.AddOtlpExporter();
        }
    });

// Health endpoint without auth, plus the LFS controllers.
var app = builder.Build();
awsSdkLog.Attach(app.Services.GetRequiredService<ILoggerFactory>());
if (registryEnabled) RegistryHosting.Map(app);
app.MapGet("/healthz", () => Results.Ok(new { ok = true, mode = isS3 ? "s3" : "azure", bucket = lfsBucket }));
app.UseRouting();
app.MapControllers();
app.Run();

static string RouteObjectKeyPrefix(HttpContext http)
{
    string org = http?.Request.RouteValues["org"]?.ToString();
    string repo = http?.Request.RouteValues["repo"]?.ToString();
    if (string.IsNullOrWhiteSpace(org) || string.IsNullOrWhiteSpace(repo))
    {
        throw new InvalidOperationException("LFS route did not include organisation and repository.");
    }

    if (org.Contains('/') || repo.Contains('/'))
    {
        throw new InvalidOperationException("LFS route values cannot contain '/'.");
    }

    return $"{org}/{repo}/";
}

sealed record FallbackS3(AmazonS3Client Client, S3BlobAdapterConfig Config);

/// <summary>Stores pulled-through objects with the gateway's own storage credential, under the repository's prefix.</summary>
sealed class S3FillStore : IFillStore
{
    readonly IAmazonS3 client;
    readonly string bucket;
    public S3FillStore(IAmazonS3 client, string bucket) { this.client = client; this.bucket = bucket; }

    public async Task<bool> ExistsAsync(string key, System.Threading.CancellationToken token)
    {
        try
        {
            await client.GetObjectMetadataAsync(bucket, key, token);
            return true;
        }
        catch (AmazonS3Exception exception) when (exception.StatusCode == System.Net.HttpStatusCode.NotFound)
        {
            return false;
        }
    }

    // The filler verified the file against its OID; multipart uploads carry
    // objects past a single PUT's 5 GiB limit, with the SDK's per-part checksums.
    public Task PutAsync(string key, string path, string oid, long size, System.Threading.CancellationToken token) =>
        new Amazon.S3.Transfer.TransferUtility(client).UploadAsync(new Amazon.S3.Transfer.TransferUtilityUploadRequest
        {
            BucketName = bucket,
            Key = key,
            FilePath = path,
            ContentType = BlobConstants.UploadMimeType,
        }, token);
}
sealed record S3FallbackConfig(
    string Bucket,
    string KeyPrefix,
    string Region,
    string EndpointUrl,
    string AccessKeyId,
    string SecretAccessKey);

sealed class WebIdentityStsCredentials : RefreshingAWSCredentials
{
    readonly string endpoint;
    readonly string roleArn;
    readonly string roleSessionName;
    readonly string tokenFile;
    static readonly HttpClient sharedHttp = new();
    readonly HttpClient http;

    public WebIdentityStsCredentials(string endpoint, string roleArn, string roleSessionName, string tokenFile, HttpClient http = null)
    {
        this.http = http ?? sharedHttp;
        this.endpoint = endpoint;
        this.roleArn = roleArn;
        this.roleSessionName = roleSessionName;
        this.tokenFile = tokenFile;
        PreemptExpiryTime = TimeSpan.FromMinutes(5);
    }

    protected override CredentialsRefreshState GenerateNewCredentials() =>
        GenerateNewCredentialsAsync().GetAwaiter().GetResult();

    protected override async Task<CredentialsRefreshState> GenerateNewCredentialsAsync()
    {
        string token = (await File.ReadAllTextAsync(tokenFile)).Trim();
        using var form = new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["Action"] = "AssumeRoleWithWebIdentity",
            ["Version"] = "2011-06-15",
            ["RoleArn"] = roleArn,
            ["RoleSessionName"] = roleSessionName,
            ["WebIdentityToken"] = token
        });
        using var response = await http.PostAsync(endpoint, form);
        string body = await response.Content.ReadAsStringAsync();
        // Throttling and server errors surface as transient so the storage
        // adapter retries them and then asks the client to retry the batch.
        if (TransientRetry.IsTransientStatus((int)response.StatusCode))
            throw new HttpRequestException($"SeaweedFS STS returned {(int)response.StatusCode}", null, response.StatusCode);
        if (!response.IsSuccessStatusCode)
            throw new InvalidOperationException($"SeaweedFS STS returned {(int)response.StatusCode}: {body}");

        var doc = XDocument.Parse(body);
        string Text(string localName) => doc.Descendants().First(x => x.Name.LocalName == localName).Value;
        var credentials = new ImmutableCredentials(
            Text("AccessKeyId"),
            Text("SecretAccessKey"),
            Text("SessionToken"));
        return new CredentialsRefreshState(credentials, DateTime.Parse(Text("Expiration")).ToUniversalTime());
    }
}
