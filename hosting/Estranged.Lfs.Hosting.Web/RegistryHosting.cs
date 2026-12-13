using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.IdentityModel.Tokens.Jwt;
using System.Net.Http;
using System.Net.Security;
using System.Runtime.ExceptionServices;
using System.Security.Authentication;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Estranged.Lfs.Data;
using Estranged.Lfs.Registry;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.IdentityModel.Protocols;
using Microsoft.IdentityModel.Protocols.OpenIdConnect;
using Microsoft.IdentityModel.Tokens;

public static class RegistryHosting
{
    public static void Configure(IServiceCollection services, IConfiguration config)
    {
        var url = config["LFS_PUBLIC_URL"] ?? "https://lfs.appmana.com";
        services.AddDbContext<RepositoryDbContext>(o => o.UseNpgsql(RepositoryDbContextFactory.ConnectionString()));
        services.AddScoped<RepositoryGrant>();
        services.AddSingleton(new RepositoryCredentialKeys(File.ReadAllText(config["LFS_CREDENTIAL_KEYS_FILE"])));
        services.AddSingleton<IIdentityVerifier>(new FederatedIdentityVerifier(config["LFS_TRUSTED_ISSUERS_JSON"], url));
        var signer = new StorageTokenIssuer(url, File.ReadAllText(config["LFS_SIGNING_KEY_FILE"]));
        services.AddSingleton(signer);
        services.AddSingleton<IStorageTokenIssuer>(signer);
        services.AddScoped<RepositoryAuthenticator>();
        services.AddScoped<IRepositoryAuthenticator>(sp => sp.GetRequiredService<RepositoryAuthenticator>());
        services.AddScoped<OciSourceService>();
        services.AddScoped(sp => new EnrollmentService(sp.GetRequiredService<RepositoryDbContext>(), sp.GetRequiredService<RepositoryCredentialKeys>(), url));
        services.AddHttpClient();
    }
    static async Task<Principal> Actor(HttpContext http)
    {
        http.Response.Headers.CacheControl = "no-store";
        string authorization = http.Request.Headers.Authorization;
        if (authorization?.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase) != true) throw new AuthenticationException();
        var identity = await http.RequestServices.GetRequiredService<IIdentityVerifier>().Verify(authorization[7..].Trim(), http.RequestAborted);
        return identity.Principal;
    }
    static async Task<IResult> Control(HttpContext context, Func<Task<IResult>> action)
    {
        context.Response.Headers.CacheControl = "no-store";
        try { return await action(); }
        catch (AuthenticationException) { return Results.Unauthorized(); }
        catch (RegistryDeniedException) { return Results.StatusCode(403); }
        catch (ArgumentException) { return Results.BadRequest(new { error = "Invalid enrollment request." }); }
        catch (JsonException) { return Results.BadRequest(new { error = "Invalid JSON." }); }
    }
    public static void Map(WebApplication app)
    {
        app.MapGet("/.well-known/jwks.json", (StorageTokenIssuer issuer) => Results.Json(issuer.Jwks));
        app.MapGet("/.well-known/openid-configuration", (StorageTokenIssuer issuer) => Results.Json(new
        {
            issuer = issuer.Issuer, jwks_uri = issuer.Issuer + "/.well-known/jwks.json",
            response_types_supported = new[] { "id_token" }, subject_types_supported = new[] { "public" },
            id_token_signing_alg_values_supported = new[] { "RS256" }
        }));
        app.MapGet("/readyz", async (RepositoryDbContext db) =>
            await db.Database.CanConnectAsync() && !(await db.Database.GetPendingMigrationsAsync()).Any() ? Results.Ok() : Results.StatusCode(503));
        app.MapGet("/api/v1/enrollments/{key}", (HttpContext http, string key, RepositoryDbContext db) => Control(http, async () =>
        {
            var actor = await Actor(http);
            if (!await db.Provisioners.AnyAsync(x => x.PrincipalKey == actor.Key && x.Enabled, http.RequestAborted)) throw new RegistryDeniedException();
            var enrollment = await db.Enrollments.AsNoTracking().Include(x => x.Repository).SingleOrDefaultAsync(x => x.OwnerKey == actor.Key && x.Key == key, http.RequestAborted);
            if (enrollment == null) return Results.NotFound();
            return Results.Ok(new { id = enrollment.RepositoryId, displayName = enrollment.Repository.DisplayName, enabled = enrollment.Repository.Enabled });
        }));
        app.MapPut("/api/v1/enrollments/{key}", (HttpContext http, string key, EnrollmentRequest request, EnrollmentService service) => Control(http, async () =>
            Results.Ok(await service.Reconcile(await Actor(http), key, request, http.RequestAborted))));
        app.MapPut("/api/v1/repositories/{id:guid}/grants/{manager}", (HttpContext http, Guid id, string manager, DesiredGrant[] grants, EnrollmentService service) => Control(http, async () =>
        {
            await service.ReconcileGrants(await Actor(http), id, manager, grants, http.RequestAborted);
            return Results.NoContent();
        }));
        app.MapDelete("/api/v1/repositories/{id:guid}/credentials", (HttpContext http, Guid id, EnrollmentService service) => Control(http, async () =>
        {
            await service.RevokeCredential(await Actor(http), id, http.RequestAborted);
            return Results.NoContent();
        }));
        MapOci(app);
    }

    static async Task<bool> AuthenticateOciAsync(HttpContext http, Guid id, LfsPermission permission)
    {
        http.Response.Headers["Docker-Distribution-Api-Version"] = "registry/2.0";
        http.Response.Headers.CacheControl = "no-store";
        var auth = http.RequestServices.GetRequiredService<RepositoryAuthenticator>();
        try
        {
            if (permission == LfsPermission.Read) await auth.AuthenticateRegistryRead(http.Request.Headers.Authorization, id.ToString("D"), http.RequestAborted);
            else await auth.Authenticate(http.Request.Headers.Authorization, id.ToString("D"), permission, http.RequestAborted);
            return true;
        }
        catch (AuthenticationException)
        {
            http.Response.Headers.WWWAuthenticate = "Basic realm=\"lfs.appmana.com\"";
            http.Response.StatusCode = 401;
            return false;
        }
        catch (UnauthorizedAccessException)
        {
            http.Response.StatusCode = 403;
            return false;
        }
    }

    public static void MapOci(WebApplication app)
    {
        app.MapMethods("/v2/", new[] { "GET", "HEAD" }, (HttpContext http) =>
        {
            http.Response.Headers["Docker-Distribution-Api-Version"] = "registry/2.0";
            if (string.IsNullOrWhiteSpace(http.Request.Headers.Authorization))
            {
                http.Response.Headers.WWWAuthenticate = "Basic realm=\"lfs.appmana.com\"";
                return Results.Unauthorized();
            }
            return Results.Ok(new { });
        });


        // The controllers that manage a repository hand its pull credential to
        // kubelet as an image pull secret.
        app.MapPost("/api/v1/repositories/{id:guid}/pull-credential", (HttpContext http, Guid id, RepositoryCredentialKeys keys, EnrollmentService service) => Control(http, async () =>
        {
            var actor = await Actor(http);
            if (!await service.CanManage(actor, id, http.RequestAborted)) throw new RegistryDeniedException();
            return Results.Ok(new PullCredentialResponse("pull", keys.PullCredential(id)));
        }));
        app.MapPost("/api/v1/repositories/{id:guid}/oci-manifests", async (HttpContext http, Guid id, OciManifestRequest request, OciSourceService oci, Func<string, IObjectStreamReader> readerFactory) =>
        {
            if (!await AuthenticateOciAsync(http, id, LfsPermission.Write)) return Results.Empty;
            try
            {
                var reader = readerFactory(id.ToString("D"));
                var fillers = http.RequestServices.GetService<Func<string, IObjectFiller>>();
                if (fillers != null)
                {
                    // An object the image needs and storage lacks is fetched from the repository's upstream.
                    var sizes = new Dictionary<string, long>(StringComparer.Ordinal);
                    foreach (var entry in request?.Entries ?? Array.Empty<OciSourceEntry>())
                        if (!entry.IsWhiteout && entry.Oid != null) sizes[entry.Oid] = entry.Size;
                    reader = new PullThroughObjectReader(reader, fillers(id.ToString("D")), sizes);
                }
                try
                {
                    var result = await oci.RegisterManifestAsync(id, request, reader, http.RequestAborted);
                    return Results.Ok(result);
                }
                finally
                {
                    if (reader is IDisposable d) d.Dispose();
                }
            }
            catch (OciManifestConflictException ex) { return Results.Conflict(new { error = ex.Message }); }
            catch (ArgumentException ex) { return Results.BadRequest(new { error = ex.Message }); }
        });

        app.MapPost("/api/v1/repositories/{id:guid}/oci-compositions", async (HttpContext http, Guid id,
            GitComposition request, OciSourceService oci) =>
        {
            if (!await AuthenticateOciAsync(http, id, LfsPermission.Write)) return Results.Empty;
            var git = http.RequestServices.GetService<HarborGitLayers>();
            if (git == null) return Results.NotFound();
            try
            {
                var layers = await git.Resolve(id, request.CommitSha, request.GitManifestDigest, http.RequestAborted, request.ContentTimestamps);
                if (layers == null) return Results.NotFound();
                var image = await oci.ComposeLinuxAsync(id, request.CommitSha, layers, http.RequestAborted, request.ContentTimestamps);
                return Results.Ok(new { tag = image.Tag, manifestDigest = image.Digest });
            }
            catch (OciManifestConflictException e) { return Results.Conflict(new { error = e.Message }); }
            catch (ArgumentException e) { return Results.BadRequest(new { error = e.Message }); }
            catch (JsonException) { return Results.BadRequest(new { error = "Invalid Git image metadata." }); }
            catch (KeyNotFoundException) { return Results.BadRequest(new { error = "Incomplete Git image metadata." }); }
        });

        app.MapMethods("/v2/{id:guid}/manifests/{reference}", new[] { "GET", "HEAD" }, async (HttpContext http, Guid id, string reference, OciSourceService oci) =>
        {
            if (!await AuthenticateOciAsync(http, id, LfsPermission.Read)) return;
            var manifest = await oci.GetManifestAsync(id, reference, http.RequestAborted);
            if (manifest == null)
            {
                http.Response.StatusCode = 404;
                return;
            }
            var payload = System.Text.Encoding.UTF8.GetBytes(manifest.ManifestJson);
            http.Response.ContentType = OciVirtualTar.ManifestMediaType;
            http.Response.Headers["Docker-Content-Digest"] = manifest.Digest;
            http.Response.ContentLength = payload.LongLength;
            if (HttpMethods.IsGet(http.Request.Method))
            {
                await http.Response.Body.WriteAsync(payload, http.RequestAborted);
            }
        });

        app.MapMethods("/v2/{id:guid}/blobs/{digest}", new[] { "GET", "HEAD" }, async (HttpContext http, Guid id, string digest, OciSourceService oci, Func<string, IObjectStreamReader> readerFactory) =>
        {
            if (!await AuthenticateOciAsync(http, id, LfsPermission.Read)) return;
            var configJson = await oci.GetConfigJsonAsync(id, digest, http.RequestAborted);
            if (configJson != null)
            {
                var payload = System.Text.Encoding.UTF8.GetBytes(configJson);
                http.Response.ContentType = OciVirtualTar.ConfigMediaType;
                http.Response.Headers["Docker-Content-Digest"] = digest;
                http.Response.ContentLength = payload.LongLength;
                if (HttpMethods.IsGet(http.Request.Method))
                {
                    await http.Response.Body.WriteAsync(payload, http.RequestAborted);
                }
                return;
            }

            var layer = await oci.GetLayerAsync(id, digest, http.RequestAborted);
            if (layer == null)
            {
                var git = http.RequestServices.GetService<HarborGitLayers>();
                if (git != null)
                {
                    var blob = await git.Locate(id, digest, HttpMethods.IsHead(http.Request.Method), http.RequestAborted);
                    if (blob.HasValue)
                    {
                        http.Response.Headers["Docker-Content-Digest"] = digest;
                        if (blob.Value.Download != null)
                            http.Response.Redirect(blob.Value.Download, permanent: false, preserveMethod: true);
                        else
                        {
                            http.Response.ContentType = "application/octet-stream";
                            http.Response.ContentLength = blob.Value.Size;
                        }
                        return;
                    }
                }
                http.Response.StatusCode = 404;
                return;
            }

            http.Response.ContentType = layer.MediaType;
            http.Response.Headers["Docker-Content-Digest"] = layer.Digest;
            http.Response.ContentLength = layer.Size;
            if (!HttpMethods.IsGet(http.Request.Method)) return;

            var entries = OciVirtualTar.DeserializeEntries(layer.EntriesJson);
            using var activity = OciSourceService.Telemetry.StartActivity("oci.stream_virtual_tar", System.Diagnostics.ActivityKind.Server);
            activity?.SetTag("lfs.repository.id", id.ToString("D"));
            activity?.SetTag("oci.layer.digest", layer.Digest);
            activity?.SetTag("oci.layer.bucket_key", layer.BucketKey);
            activity?.SetTag("oci.layer.size_bytes", layer.Size);
            activity?.SetTag("oci.layer.entry_count", entries.Length);
            activity?.SetTag("oci.os", layer.Os);
            activity?.SetTag("appmana.sampling.reason", "network_trace");
            var reader = readerFactory(id.ToString("D"));
            try
            {
                await OciVirtualTar.WriteLayerAsync(entries, layer.Os, reader, http.Response.Body, http.RequestAborted, layer.TarFormat);
            }
            finally
            {
                if (reader is IDisposable d) d.Dispose();
            }
        });
    }
}

public sealed record GitComposition(string CommitSha, string GitManifestDigest, bool ContentTimestamps = false);
public sealed record PullCredentialResponse(string Username, string Password);
public sealed record TrustedIssuer(string Issuer, string CaFile = null, string DiscoveryTokenFile = null);
public sealed class FederatedIdentityVerifier : IIdentityVerifier
{
    readonly Dictionary<string, ConfigurationManager<OpenIdConnectConfiguration>> issuers = new(StringComparer.Ordinal);
    readonly string audience;
    public static readonly TransientRetryPolicy DefaultRetryPolicy = new()
    {
        MaxAttempts = 3, InitialDelay = TimeSpan.FromMilliseconds(250), MaxDelay = TimeSpan.FromSeconds(1), AttemptTimeout = TimeSpan.FromSeconds(5)
    };
    public FederatedIdentityVerifier(string document, string audience, Func<TrustedIssuer, HttpClient> clients = null, TransientRetryPolicy retryPolicy = null)
    {
        this.audience = audience;
        var definitions = JsonSerializer.Deserialize<TrustedIssuer[]>(document, new JsonSerializerOptions { PropertyNameCaseInsensitive = true });
        if (definitions == null || definitions.Length == 0) throw new ArgumentException("Trusted issuers required.");
        foreach (var definition in definitions)
        {
            new Principal(definition.Issuer, "configuration").Validate();
            var handler = new HttpClientHandler { AllowAutoRedirect = false };
            if (definition.CaFile != null)
            {
                var root = X509Certificate2.CreateFromPem(File.ReadAllText(definition.CaFile));
                handler.ServerCertificateCustomValidationCallback = (_, cert, _, errors) =>
                {
                    if (cert == null || (errors & SslPolicyErrors.RemoteCertificateNameMismatch) != 0) return false;
                    using var chain = new X509Chain();
                    chain.ChainPolicy.TrustMode = X509ChainTrustMode.CustomRootTrust;
                    chain.ChainPolicy.CustomTrustStore.Add(root);
                    chain.ChainPolicy.RevocationMode = X509RevocationMode.NoCheck;
                    return chain.Build(cert);
                };
            }
            var client = clients?.Invoke(definition) ?? new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(15) };
            var retriever = new IssuerDocumentRetriever(client, definition, retryPolicy ?? DefaultRetryPolicy);
            issuers.Add(definition.Issuer, new ConfigurationManager<OpenIdConnectConfiguration>(definition.Issuer.TrimEnd('/') + "/.well-known/openid-configuration", new OpenIdConnectConfigurationRetriever(), retriever));
        }
    }
    public async Task<VerifiedIdentity> Verify(string assertion, CancellationToken token)
    {
        if (string.IsNullOrEmpty(assertion) || assertion.Length > 32768) throw new AuthenticationException();
        var handler = new JwtSecurityTokenHandler { MapInboundClaims = false };
        try
        {
            var untrusted = handler.ReadJwtToken(assertion);
            // Unverified issuer selects only a preconfigured trust root. It
            // never supplies an arbitrary discovery URL or authorization claim.
            if (!issuers.TryGetValue(untrusted.Issuer, out var manager)) throw new AuthenticationException();
            var configuration = await manager.GetConfigurationAsync(token);
            if (configuration.Issuer != untrusted.Issuer) throw new AuthenticationException();
            ClaimsPrincipal principal;
            SecurityToken validated;
            try { principal = handler.ValidateToken(assertion, Parameters(configuration), out validated); }
            catch (SecurityTokenSignatureKeyNotFoundException)
            {
                manager.RequestRefresh();
                configuration = await manager.GetConfigurationAsync(token);
                principal = handler.ValidateToken(assertion, Parameters(configuration), out validated);
            }
            var subject = principal.FindAll("sub").Single().Value;
            var identity = new Principal(configuration.Issuer, subject); identity.Validate();
            return new VerifiedIdentity(identity, validated.ValidTo);
        }
        // An issuer whose discovery or keys are briefly unreachable has not
        // judged the identity; the configuration manager wraps that failure.
        catch (Exception ex) when (Transient(ex) is TransientUpstreamException transient)
        { ExceptionDispatchInfo.Capture(transient).Throw(); throw; }
        catch (Exception ex) when (ex is SecurityTokenException || ex is ArgumentException || ex is InvalidOperationException)
        { throw new AuthenticationException("Invalid identity."); }
    }
    static TransientUpstreamException Transient(Exception exception)
    {
        for (var current = exception; current != null; current = current.InnerException)
            if (current is TransientUpstreamException transient) return transient;
        return null;
    }
    TokenValidationParameters Parameters(OpenIdConnectConfiguration configuration) => new()
    {
        ValidateIssuer = true, ValidIssuer = configuration.Issuer,
        ValidateAudience = true, ValidAudience = audience,
        ValidateLifetime = true, RequireExpirationTime = true, ClockSkew = TimeSpan.Zero,
        RequireSignedTokens = true, ValidateIssuerSigningKey = true,
        IssuerSigningKeys = configuration.SigningKeys,
        ValidAlgorithms = new[] { SecurityAlgorithms.RsaSha256, SecurityAlgorithms.RsaSha384, SecurityAlgorithms.RsaSha512, SecurityAlgorithms.EcdsaSha256 }
    };
}
sealed class IssuerDocumentRetriever : IDocumentRetriever
{
    readonly HttpClient client;
    readonly TrustedIssuer issuer;
    readonly TransientRetryPolicy retryPolicy;
    public IssuerDocumentRetriever(HttpClient client, TrustedIssuer issuer, TransientRetryPolicy retryPolicy) { this.client = client; this.issuer = issuer; this.retryPolicy = retryPolicy; }
    public async Task<string> GetDocumentAsync(string address, CancellationToken cancel)
    {
        var uri = new Uri(address);
        if (uri.Scheme != "https" || uri.GetLeftPart(UriPartial.Authority) != new Uri(issuer.Issuer).GetLeftPart(UriPartial.Authority)) throw new AuthenticationException("Discovery origin is not trusted.");
        return await TransientRetry.ExecuteAsync("identity issuer discovery", retryPolicy, TransientRetry.IsTransientNetworkFailure, async attempt =>
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, uri);
            if (issuer.DiscoveryTokenFile != null)
                request.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", (await File.ReadAllTextAsync(issuer.DiscoveryTokenFile, attempt)).Trim());
            using var response = await client.SendAsync(request, attempt);
            response.EnsureSuccessStatusCode();
            return await response.Content.ReadAsStringAsync(attempt);
        }, cancel);
    }
}
public sealed class StorageTokenIssuer : IStorageTokenIssuer, IDisposable
{
    readonly RSA rsa;
    readonly SigningCredentials signing;
    public string Issuer { get; }
    public object Jwks { get; }
    public StorageTokenIssuer(string issuer, string pem)
    {
        Issuer = issuer.TrimEnd('/');
        rsa = RSA.Create(); rsa.ImportFromPem(pem);
        if (rsa.KeySize < 2048) throw new ArgumentException("RSA key is too small.");
        var key = new RsaSecurityKey(rsa);
        key.KeyId = Base64UrlEncoder.Encode(SHA256.HashData(rsa.ExportSubjectPublicKeyInfo()));
        signing = new SigningCredentials(key, SecurityAlgorithms.RsaSha256);
        var pub = rsa.ExportParameters(false);
        Jwks = new { keys = new[] { new { kty = "RSA", use = "sig", alg = "RS256", kid = key.KeyId, n = Base64UrlEncoder.Encode(pub.Modulus), e = Base64UrlEncoder.Encode(pub.Exponent) } } };
    }
    public string Issue(Guid repositoryId, string storagePrefix, bool write, DateTime expiresAt)
    {
        if (repositoryId == Guid.Empty || !RepositoryGrant.IsStoragePrefix(storagePrefix)) throw new ArgumentException("Invalid storage binding.");
        var now = DateTime.UtcNow;
        expiresAt = expiresAt < now.AddMinutes(5) ? expiresAt : now.AddMinutes(5);
        if (expiresAt <= now) throw new AuthenticationException("Expired identity.");
        var claims = new[] { new Claim("sub", "r/" + repositoryId.ToString("D")), new Claim("repository_id", repositoryId.ToString("D")),
            new Claim("storage_prefix", storagePrefix), new Claim("seaweedfs_policies", write ? "lfs-repository-rw" : "lfs-repository-read"), new Claim("jti", Guid.NewGuid().ToString("N")) };
        return new JwtSecurityTokenHandler().WriteToken(new JwtSecurityToken(Issuer, RepositoryGrant.StorageAudience, claims, now, expiresAt, signing));
    }
    public void Dispose() => rsa.Dispose();
}
