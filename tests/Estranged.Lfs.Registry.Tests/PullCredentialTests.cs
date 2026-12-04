using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Authentication;
using System.Text;
using Estranged.Lfs.Data;
using Estranged.Lfs.Registry;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Moq;
using Npgsql;
using Xunit;

namespace Estranged.Lfs.Registry.Tests;

// Kubelet pulls source images with a stable credential that can read one
// repository's /v2 manifests and blobs and nothing else.
public sealed class PullCredentialTests : IAsyncLifetime
{
    string connection;
    readonly string database = "lfs_pull_test_" + Guid.NewGuid().ToString("N");
    readonly Principal owner = new("https://issuer.test", "controller-a");
    static readonly RepositoryCredentialKeys Keys = new("{\"active\":\"v2\",\"keys\":{\"v1\":\"AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA=\",\"v2\":\"AQEBAQEBAQEBAQEBAQEBAQEBAQEBAQEBAQEBAQEBAQE=\"}}");
    string Admin => Environment.GetEnvironmentVariable("LFS_TEST_POSTGRES") ?? throw new InvalidOperationException("Run scripts/test-registry.sh or set LFS_TEST_POSTGRES to a disposable PostgreSQL server.");
    RepositoryDbContext Db() => new(new DbContextOptionsBuilder<RepositoryDbContext>().UseNpgsql(connection).Options);
    EnrollmentResult a, b;

    public async Task InitializeAsync()
    {
        await using var admin = new NpgsqlConnection(Admin); await admin.OpenAsync();
        await using (var command = new NpgsqlCommand($"CREATE DATABASE {database}", admin)) await command.ExecuteNonQueryAsync();
        connection = new NpgsqlConnectionStringBuilder(Admin) { Database = database }.ConnectionString;
        await using var db = Db(); await db.Database.MigrateAsync();
        db.Provisioners.Add(new Provisioner { PrincipalKey = owner.Key, Issuer = owner.Issuer, Subject = owner.Subject, Enabled = true });
        await db.SaveChangesAsync();
        var service = new EnrollmentService(db, Keys, "https://lfs.test");
        a = await service.Reconcile(owner, "repo-a", new("a", "project-a", Array.Empty<DesiredGrant>(), true), default);
        b = await service.Reconcile(owner, "repo-b", new("b", "project-b", Array.Empty<DesiredGrant>(), true), default);
    }

    public async Task DisposeAsync()
    {
        NpgsqlConnection.ClearAllPools();
        await using var admin = new NpgsqlConnection(Admin); await admin.OpenAsync();
        await using var command = new NpgsqlCommand($"DROP DATABASE {database} WITH (FORCE)", admin); await command.ExecuteNonQueryAsync();
    }

    static string Basic(string user, string password) => "Basic " + Convert.ToBase64String(Encoding.UTF8.GetBytes(user + ":" + password));

    (RepositoryAuthenticator, RepositoryGrant, Mock<IStorageTokenIssuer>) Authenticator(RepositoryDbContext db)
    {
        var issuer = new Mock<IStorageTokenIssuer>();
        issuer.Setup(x => x.Issue(It.IsAny<Guid>(), It.IsAny<string>(), It.IsAny<bool>(), It.IsAny<DateTime>())).Returns("storage-token");
        var grant = new RepositoryGrant();
        return (new RepositoryAuthenticator(db, Keys, Mock.Of<IIdentityVerifier>(), issuer.Object, grant), grant, issuer);
    }

    [Fact] public void PullCredentialIsStableAndDistinctPerRepository()
    {
        Assert.Equal(Keys.PullCredential(a.Id), Keys.PullCredential(a.Id));
        Assert.NotEqual(Keys.PullCredential(a.Id), Keys.PullCredential(b.Id));
        Assert.True(Keys.VerifyPull(a.Id, Keys.PullCredential(a.Id)));
        Assert.False(Keys.VerifyPull(b.Id, Keys.PullCredential(a.Id)));
        Assert.NotEqual(a.Credential, Keys.PullCredential(a.Id));
    }

    [Fact] public void PullCredentialsFromAnEarlierKeyVersionStillVerify()
    {
        var earlier = new RepositoryCredentialKeys("{\"active\":\"v1\",\"keys\":{\"v1\":\"AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA=\"}}");
        Assert.True(Keys.VerifyPull(a.Id, earlier.PullCredential(a.Id)));
        Assert.False(Keys.VerifyPull(a.Id, earlier.PullCredential(a.Id).Replace(".v1.", ".v9.")));
    }

    [Fact] public async Task PullCredentialReadsItsRepositoryRegistry()
    {
        await using var db = Db();
        var (authenticator, grant, issuer) = Authenticator(db);
        await authenticator.AuthenticateRegistryRead(Basic("pull", Keys.PullCredential(a.Id)), a.Id.ToString("D"), default);
        Assert.Equal(a.Id.ToString("D"), grant.RepositoryId);
        Assert.Equal("storage-token", grant.AccessToken);
        issuer.Verify(x => x.Issue(a.Id, It.IsAny<string>(), false, It.IsAny<DateTime>()), Times.Once);
    }

    [Fact] public async Task PullCredentialCannotReadAnotherRepository()
    {
        await using var db = Db();
        var (authenticator, grant, _) = Authenticator(db);
        await Assert.ThrowsAsync<AuthenticationException>(() => authenticator.AuthenticateRegistryRead(Basic("pull", Keys.PullCredential(a.Id)), b.Id.ToString("D"), default));
        Assert.Null(grant.AccessToken);
    }

    [Theory]
    [InlineData(LfsPermission.Write)]
    [InlineData(LfsPermission.Read)]
    public async Task PullCredentialIsRejectedOutsideRegistryReads(LfsPermission permission)
    {
        await using var db = Db();
        var (authenticator, grant, _) = Authenticator(db);
        await Assert.ThrowsAsync<AuthenticationException>(() => authenticator.Authenticate(Basic("pull", Keys.PullCredential(a.Id)), a.Id.ToString("D"), permission, default));
        await Assert.ThrowsAsync<AuthenticationException>(() => authenticator.Authenticate(Basic("t", Keys.PullCredential(a.Id)), a.Id.ToString("D"), permission, default));
        Assert.Null(grant.AccessToken);
    }

    [Fact] public async Task PullCredentialOfADisabledRepositoryIsRejected()
    {
        await using (var db = Db())
        {
            var repository = await db.Repositories.SingleAsync(x => x.Id == a.Id);
            repository.Enabled = false;
            await db.SaveChangesAsync();
        }
        await using var check = Db();
        var (authenticator, _, _) = Authenticator(check);
        await Assert.ThrowsAnyAsync<Exception>(() => authenticator.AuthenticateRegistryRead(Basic("pull", Keys.PullCredential(a.Id)), a.Id.ToString("D"), default));
    }

    [Fact] public async Task RegistryEndpointsEnforcePullScope()
    {
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        builder.Services.AddDbContext<RepositoryDbContext>(o => o.UseNpgsql(connection));
        builder.Services.AddScoped<RepositoryGrant>();
        builder.Services.AddSingleton(Keys);
        var identities = new Mock<IIdentityVerifier>();
        identities.Setup(x => x.Verify("owner-token", It.IsAny<CancellationToken>())).ReturnsAsync(new VerifiedIdentity(owner, DateTime.UtcNow.AddMinutes(5)));
        identities.Setup(x => x.Verify("stranger-token", It.IsAny<CancellationToken>())).ReturnsAsync(new VerifiedIdentity(new Principal("https://issuer.test", "stranger"), DateTime.UtcNow.AddMinutes(5)));
        builder.Services.AddSingleton(identities.Object);
        builder.Services.AddScoped(sp => new EnrollmentService(sp.GetRequiredService<RepositoryDbContext>(), Keys, "https://lfs.test"));
        var issuer = new Mock<IStorageTokenIssuer>();
        issuer.Setup(x => x.Issue(It.IsAny<Guid>(), It.IsAny<string>(), It.IsAny<bool>(), It.IsAny<DateTime>())).Returns("storage-token");
        builder.Services.AddSingleton(issuer.Object);
        builder.Services.AddScoped<RepositoryAuthenticator>();
        builder.Services.AddScoped<IRepositoryAuthenticator>(sp => sp.GetRequiredService<RepositoryAuthenticator>());
        builder.Services.AddScoped<OciSourceService>();
        builder.Services.AddSingleton<Func<string, IObjectStreamReader>>(_ => _ => null!);
        await using var app = builder.Build();
        RegistryHosting.MapOci(app);
        await app.StartAsync();
        try
        {
            var address = app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.Single();
            using var client = new HttpClient { BaseAddress = new Uri(address) };
            async Task<HttpStatusCode> Send(HttpMethod method, string path, string authorization, HttpContent content = null)
            {
                using var request = new HttpRequestMessage(method, path) { Content = content };
                request.Headers.TryAddWithoutValidation("Authorization", authorization);
                using var response = await client.SendAsync(request);
                return response.StatusCode;
            }
            var pullA = Basic("pull", Keys.PullCredential(a.Id));

            using (var derive = new HttpRequestMessage(HttpMethod.Post, $"/api/v1/repositories/{a.Id}/pull-credential"))
            {
                derive.Headers.TryAddWithoutValidation("Authorization", "Bearer owner-token");
                using var response = await client.SendAsync(derive);
                Assert.Equal(HttpStatusCode.OK, response.StatusCode);
                var body = await response.Content.ReadFromJsonAsync<PullCredentialResponse>();
                Assert.Equal("pull", body!.Username);
                Assert.Equal(Keys.PullCredential(a.Id), body.Password);
            }
            Assert.Equal(HttpStatusCode.Unauthorized, await Send(HttpMethod.Post, $"/api/v1/repositories/{a.Id}/pull-credential", pullA));
            Assert.Equal(HttpStatusCode.Unauthorized, await Send(HttpMethod.Post, $"/api/v1/repositories/{a.Id}/pull-credential", Basic("t", a.Credential)));
            Assert.Equal(HttpStatusCode.Forbidden, await Send(HttpMethod.Post, $"/api/v1/repositories/{a.Id}/pull-credential", "Bearer stranger-token"));

            Assert.Equal(HttpStatusCode.NotFound, await Send(HttpMethod.Get, $"/v2/{a.Id}/manifests/{new string('1', 40)}-linux", pullA));
            Assert.Equal(HttpStatusCode.NotFound, await Send(HttpMethod.Head, $"/v2/{a.Id}/blobs/sha256:{new string('0', 64)}", pullA));
            Assert.Equal(HttpStatusCode.Unauthorized, await Send(HttpMethod.Get, $"/v2/{b.Id}/manifests/{new string('1', 40)}-linux", pullA));
            Assert.Equal(HttpStatusCode.Unauthorized, await Send(HttpMethod.Head, $"/v2/{b.Id}/blobs/sha256:{new string('0', 64)}", pullA));

            var manifest = JsonContent.Create(new OciManifestRequest(new string('1', 40), "linux", Array.Empty<OciSourceEntry>()));
            Assert.Equal(HttpStatusCode.Unauthorized, await Send(HttpMethod.Post, $"/api/v1/repositories/{a.Id}/oci-manifests", pullA, manifest));
        }
        finally
        {
            await app.StopAsync();
        }
    }
}
