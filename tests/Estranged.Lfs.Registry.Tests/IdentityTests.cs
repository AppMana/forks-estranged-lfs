using System.IdentityModel.Tokens.Jwt;
using System.Net;
using System.Security.Authentication;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Text.Json;
using Estranged.Lfs.Data;
using Microsoft.IdentityModel.Tokens;
using Xunit;

namespace Estranged.Lfs.Registry.Tests;
public sealed class IdentityTests
{
    sealed class Discovery : HttpMessageHandler
    {
        public int Calls;
        public HttpStatusCode Status = HttpStatusCode.OK;
        public readonly Queue<object> Script = new();
        readonly string jwks;
        public Discovery(RSA rsa)
        {
            var p = rsa.ExportParameters(false);
            jwks = JsonSerializer.Serialize(new { keys = new[] { new { kty = "RSA", kid = "test", use = "sig", alg = "RS256", n = Base64UrlEncoder.Encode(p.Modulus), e = Base64UrlEncoder.Encode(p.Exponent) } } });
        }
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            Calls++;
            Assert.Equal("https://identity.test", request.RequestUri.GetLeftPart(UriPartial.Authority));
            var status = Status;
            if (Script.TryDequeue(out var step))
            {
                if (step is Exception failure) throw failure;
                status = (HttpStatusCode)step;
            }
            var json = request.RequestUri.AbsolutePath == "/keys" ? jwks : "{\"issuer\":\"https://identity.test\",\"jwks_uri\":\"https://identity.test/keys\"}";
            return Task.FromResult(new HttpResponseMessage(status) { Content = new StringContent(json) });
        }
    }
    static string Token(RSA rsa, string issuer = "https://identity.test", string audience = "https://lfs.test", bool expired = false)
    {
        var now = DateTime.UtcNow;
        var signing = new SigningCredentials(new RsaSecurityKey(rsa) { KeyId = "test" }, SecurityAlgorithms.RsaSha256);
        return new JwtSecurityTokenHandler().WriteToken(new JwtSecurityToken(issuer, audience, new[] { new Claim("sub", "controller") }, now.AddMinutes(-10), expired ? now.AddMinutes(-1) : now.AddMinutes(5), signing));
    }
    [Theory]
    [InlineData("valid")]
    [InlineData("audience")]
    [InlineData("expired")]
    [InlineData("signature")]
    [InlineData("issuer")]
    public async Task FederationValidatesSignatureIssuerAudienceAndExpiry(string scenario)
    {
        using var rsa = RSA.Create(2048); using var attacker = RSA.Create(2048);
        using var discovery = new Discovery(rsa); using var client = new HttpClient(discovery);
        var verifier = new FederatedIdentityVerifier("[{\"issuer\":\"https://identity.test\"}]", "https://lfs.test", _ => client);
        var token = Token(scenario == "signature" ? attacker : rsa, scenario == "issuer" ? "https://attacker.test" : "https://identity.test", scenario == "audience" ? "other-service" : "https://lfs.test", scenario == "expired");
        if (scenario == "valid") Assert.Equal("controller", (await verifier.Verify(token, default)).Principal.Subject);
        else await Assert.ThrowsAsync<AuthenticationException>(() => verifier.Verify(token, default));
        if (scenario == "issuer") Assert.Equal(0, discovery.Calls);
    }
    static readonly TransientRetryPolicy Fast = new() { MaxAttempts = 3, InitialDelay = TimeSpan.Zero, MaxDelay = TimeSpan.Zero };

    [Fact]
    public async Task TransientDiscoveryFailuresAreRetried()
    {
        using var rsa = RSA.Create(2048);
        using var discovery = new Discovery(rsa); using var client = new HttpClient(discovery);
        discovery.Script.Enqueue(HttpStatusCode.ServiceUnavailable);
        discovery.Script.Enqueue(new HttpRequestException("Connection refused"));
        var verifier = new FederatedIdentityVerifier("[{\"issuer\":\"https://identity.test\"}]", "https://lfs.test", _ => client, Fast);
        Assert.Equal("controller", (await verifier.Verify(Token(rsa), default)).Principal.Subject);
    }

    [Fact]
    public async Task UnavailableDiscoveryAsksTheClientToRetryAndRecoversOnTheNextRequest()
    {
        using var rsa = RSA.Create(2048);
        using var discovery = new Discovery(rsa) { Status = HttpStatusCode.BadGateway }; using var client = new HttpClient(discovery);
        var verifier = new FederatedIdentityVerifier("[{\"issuer\":\"https://identity.test\"}]", "https://lfs.test", _ => client, Fast);
        await Assert.ThrowsAsync<TransientUpstreamException>(() => verifier.Verify(Token(rsa), default));
        Assert.Equal(3, discovery.Calls);
        discovery.Status = HttpStatusCode.OK;
        Assert.Equal("controller", (await verifier.Verify(Token(rsa), default)).Principal.Subject);
    }

    [Fact]
    public async Task DiscoveryRejectionIsAnAuthenticationFailureWithoutRetry()
    {
        using var rsa = RSA.Create(2048);
        using var discovery = new Discovery(rsa) { Status = HttpStatusCode.NotFound }; using var client = new HttpClient(discovery);
        var verifier = new FederatedIdentityVerifier("[{\"issuer\":\"https://identity.test\"}]", "https://lfs.test", _ => client, Fast);
        await Assert.ThrowsAsync<AuthenticationException>(() => verifier.Verify(Token(rsa), default));
        Assert.Equal(1, discovery.Calls);
    }

    // SeaweedFS STS checks nbf with no leeway on a clock a few milliseconds
    // behind ours; a token stamped "not before now" fails there whenever it is
    // minted in the first milliseconds of a second.
    [Fact] public void StorageTokensAreValidAtOnceOnAVerifierWhoseClockTrailsOurs()
    {
        using var rsa = RSA.Create(2048); using var issuer = new StorageTokenIssuer("https://lfs.test", rsa.ExportRSAPrivateKeyPem());
        var token = issuer.Issue(Guid.NewGuid(), "AppMana/lbxx/", false, DateTime.UtcNow.AddHours(1));
        var trailing = DateTime.UtcNow.AddSeconds(-1);
        new JwtSecurityTokenHandler().ValidateToken(token, new TokenValidationParameters
        {
            ValidIssuer = "https://lfs.test", ValidAudience = RepositoryGrant.StorageAudience,
            IssuerSigningKey = new RsaSecurityKey(rsa), ClockSkew = TimeSpan.Zero,
            LifetimeValidator = (notBefore, expires, _, _) => (notBefore == null || notBefore <= trailing) && expires > trailing,
        }, out _);
    }

    [Fact] public void StorageTokensCarryOnlyValidatedScopeAndBoundedLifetime()
    {
        using var rsa = RSA.Create(2048); using var issuer = new StorageTokenIssuer("https://lfs.test", rsa.ExportRSAPrivateKeyPem());
        var id = Guid.NewGuid();
        var token = issuer.Issue(id, "AppMana/lbxx/", false, DateTime.UtcNow.AddHours(1));
        new JwtSecurityTokenHandler().ValidateToken(token, new TokenValidationParameters
        {
            ValidIssuer = "https://lfs.test", ValidAudience = RepositoryGrant.StorageAudience,
            IssuerSigningKey = new RsaSecurityKey(rsa), ClockSkew = TimeSpan.Zero
        }, out var validated);
        var jwt = (JwtSecurityToken)validated;
        Assert.Equal("lfs-repository-read", jwt.Claims.Single(x => x.Type == "seaweedfs_policies").Value);
        Assert.Equal("AppMana/lbxx/", jwt.Claims.Single(x => x.Type == "storage_prefix").Value);
        Assert.Equal(id.ToString(), jwt.Claims.Single(x => x.Type == "repository_id").Value);
        Assert.InRange(jwt.ValidTo - DateTime.UtcNow, TimeSpan.FromMinutes(4), TimeSpan.FromMinutes(5));
        Assert.DoesNotContain("private", JsonSerializer.Serialize(issuer.Jwks));
    }
    [Fact] public void KubernetesTrustAcceptsCertificateOnlyPemWithoutPrivateKey()
    {
        using var rsa = RSA.Create(2048);
        var request = new System.Security.Cryptography.X509Certificates.CertificateRequest("CN=test-ca", rsa, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        using var certificate = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddMinutes(-1), DateTimeOffset.UtcNow.AddDays(1));
        var path = Path.GetTempFileName();
        try
        {
            File.WriteAllText(path, certificate.ExportCertificatePem());
            var document = JsonSerializer.Serialize(new[] { new TrustedIssuer("https://kubernetes.default.svc", path) });
            _ = new FederatedIdentityVerifier(document, "https://lfs.test");
        }
        finally { File.Delete(path); }
    }

}
