using System.Formats.Tar;
using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using Estranged.Lfs.Data;
using Estranged.Lfs.Registry;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Xunit;

namespace Estranged.Lfs.Registry.Tests;

public sealed class OciSourceUnitTests
{
    private sealed class CountingBlobReader : IObjectStreamReader
    {
        private readonly Dictionary<string, byte[]> blobs;
        public Dictionary<string, int> ReadCounts { get; } = new(StringComparer.Ordinal);

        public CountingBlobReader(Dictionary<string, byte[]> blobs) => this.blobs = blobs;

        public Task<Stream> OpenReadAsync(string oid, CancellationToken token)
        {
            ReadCounts[oid] = ReadCounts.GetValueOrDefault(oid) + 1;
            return Task.FromResult<Stream>(new MemoryStream(blobs[oid], writable: false));
        }
    }

    private static string HexSha256(byte[] bytes) => Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();

    private sealed class ForwardOnlyStream : Stream
    {
        private readonly Stream inner;
        public ForwardOnlyStream(byte[] bytes) => inner = new MemoryStream(bytes, writable: false);
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override int Read(byte[] buffer, int offset, int count) => inner.Read(buffer, offset, count);
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    // Object storage answers with response streams that cannot seek, like the registration's hashing sink.
    private sealed class StorageBlobReader : IObjectStreamReader
    {
        private readonly Dictionary<string, byte[]> blobs;
        public StorageBlobReader(Dictionary<string, byte[]> blobs) => this.blobs = blobs;
        public Task<Stream> OpenReadAsync(string oid, CancellationToken token) =>
            Task.FromResult<Stream>(new ForwardOnlyStream(blobs[oid]));
    }

    [Theory]
    [InlineData("linux")]
    [InlineData("windows")]
    public async Task VirtualTarStreamsBlobsThatCannotSeekIntoOutputsThatCannotSeek(string os)
    {
        var meta = Encoding.UTF8.GetBytes("fileFormatVersion: 2\nguid: 0123\n");
        var model = Enumerable.Range(0, 70000).Select(i => (byte)i).ToArray();
        var blobs = new Dictionary<string, byte[]> { [HexSha256(meta)] = meta, [HexSha256(model)] = model };
        var entries = new[]
        {
            new OciSourceEntry("Assets/Props/Chair.fbx", HexSha256(model), model.Length, "0644"),
            new OciSourceEntry("Assets/Props/Chair.fbx.meta", HexSha256(meta), meta.Length, "0644"),
        };

        var (digest, size) = await OciVirtualTar.ComputeLayerDigestAndSizeAsync(entries, os, new StorageBlobReader(blobs), default);

        await using var expected = new MemoryStream();
        await OciVirtualTar.WriteLayerAsync(entries, os, new CountingBlobReader(blobs), expected, default);
        Assert.Equal(expected.Length, size);
        Assert.Equal(OciVirtualTar.Sha256Prefixed(expected.ToArray()), digest);
    }

    [Theory]
    [InlineData(-1)]
    [InlineData(1)]
    public async Task VirtualTarRefusesBlobsWhoseLengthDiffersFromTheEntry(int difference)
    {
        var bytes = Encoding.UTF8.GetBytes("stored object");
        var oid = HexSha256(bytes);
        var entries = new[] { new OciSourceEntry("Assets/a.txt", oid, bytes.Length + difference, "0644") };
        await Assert.ThrowsAsync<InvalidDataException>(() =>
            OciVirtualTar.ComputeLayerDigestAndSizeAsync(entries, "linux", new StorageBlobReader(new() { [oid] = bytes }), default));
    }

    [Theory]
    [InlineData("linux", "Assets/Art/hero.png", "Assets/Art/.wh.old.png")]
    [InlineData("windows", "Files/Assets/Art/hero.png", "Files/Assets/Art/.wh.old.png")]
    public async Task VirtualTarDigestMatchesStreamedBytesForLinuxAndWindowsFromSingleBlob(
        string os, string expectedFile, string expectedWhiteout)
    {
        var heroBytes = Encoding.UTF8.GetBytes("PNG-FAKE-HERO-CONTENT-1234567890");
        var heroOid = HexSha256(heroBytes);
        var reader = new CountingBlobReader(new() { [heroOid] = heroBytes });

        var entries = new[]
        {
            new OciSourceEntry("Assets/Art/hero.png", heroOid, heroBytes.Length, "0644"),
            new OciSourceEntry("Assets/Art/old.png", null, 0, "0644", IsWhiteout: true),
        };

        var (digest, size) = await OciVirtualTar.ComputeLayerDigestAndSizeAsync(entries, os, reader, default);

        await using var streamed = new MemoryStream();
        await OciVirtualTar.WriteLayerAsync(entries, os, reader, streamed, default);
        var streamedBytes = streamed.ToArray();

        Assert.Equal(size, streamedBytes.LongLength);
        Assert.Equal(digest, OciVirtualTar.Sha256Prefixed(streamedBytes));

        streamed.Position = 0;
        var seen = new Dictionary<string, byte[]>();
        await using var tarReader = new TarReader(streamed);
        while (await tarReader.GetNextEntryAsync() is { } entry)
        {
            using var copy = new MemoryStream();
            if (entry.DataStream != null) await entry.DataStream.CopyToAsync(copy);
            seen[entry.Name] = copy.ToArray();
        }

        Assert.Equal(heroBytes, seen[expectedFile]);
        Assert.Empty(seen[expectedWhiteout]);
    }

    [Theory]
    [InlineData("../etc/passwd")]
    [InlineData("/abs/path.png")]
    [InlineData("C:/Windows/win.ini")]
    [InlineData("Assets/../secret.txt")]
    public void RejectsUnsafePaths(string badPath)
    {
        Assert.Throws<ArgumentException>(() => OciVirtualTar.NormalizeRelativePath(badPath));
    }

    [Theory]
    [InlineData("GET")]
    [InlineData("HEAD")]
    public async Task V2PingSupportsGetAndHeadForUnauthenticatedAndAuthenticatedRequests(string method)
    {
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        builder.Services.AddScoped<OciSourceService>(_ => null!);
        builder.Services.AddSingleton<Func<string, IObjectStreamReader>>(_ => _ => null!);
        builder.Services.AddScoped<EnrollmentService>(_ => null!);
        builder.Services.AddSingleton<RepositoryCredentialKeys>(_ => null!);
        await using var app = builder.Build();
        RegistryHosting.MapOci(app);
        await app.StartAsync();
        try
        {
            var address = app.Services.GetRequiredService<IServer>()
                .Features.Get<IServerAddressesFeature>()!
                .Addresses.Single();

            using var client = new HttpClient { BaseAddress = new Uri(address) };

            using var unauthReq = new HttpRequestMessage(new HttpMethod(method), "/v2/");
            using var unauthResp = await client.SendAsync(unauthReq);
            Assert.Equal(HttpStatusCode.Unauthorized, unauthResp.StatusCode);
            Assert.Equal("registry/2.0", unauthResp.Headers.GetValues("Docker-Distribution-Api-Version").Single());
            Assert.Contains("Basic realm=\"lfs.appmana.com\"", unauthResp.Headers.WwwAuthenticate.ToString());

            using var authReq = new HttpRequestMessage(new HttpMethod(method), "/v2/");
            authReq.Headers.Authorization = new AuthenticationHeaderValue("Basic", Convert.ToBase64String(Encoding.UTF8.GetBytes("user:pass")));
            using var authResp = await client.SendAsync(authReq);
            Assert.Equal(HttpStatusCode.OK, authResp.StatusCode);
            Assert.Equal("registry/2.0", authResp.Headers.GetValues("Docker-Distribution-Api-Version").Single());
            if (method == "HEAD")
            {
                Assert.Empty(await authResp.Content.ReadAsByteArrayAsync());
            }
        }
        finally
        {
            await app.StopAsync();
        }
    }
}

public sealed class OciSourcePostgresTests : IAsyncLifetime
{
    string connection;
    readonly string database = "lfs_oci_test_" + Guid.NewGuid().ToString("N");
    readonly Guid repositoryId = Guid.NewGuid();
    string Admin => Environment.GetEnvironmentVariable("LFS_TEST_POSTGRES")
        ?? throw new InvalidOperationException("Run scripts/test-registry.sh or set LFS_TEST_POSTGRES to a disposable PostgreSQL server.");

    RepositoryDbContext Db() => new(new DbContextOptionsBuilder<RepositoryDbContext>().UseNpgsql(connection).Options);

    public async Task InitializeAsync()
    {
        await using var admin = new NpgsqlConnection(Admin); await admin.OpenAsync();
        await using (var cmd = new NpgsqlCommand($"CREATE DATABASE {database}", admin)) await cmd.ExecuteNonQueryAsync();
        connection = new NpgsqlConnectionStringBuilder(Admin) { Database = database }.ConnectionString;
        await using var db = Db();
        await db.Database.MigrateAsync();
        db.Repositories.Add(new LfsRepository
        {
            Id = repositoryId,
            DisplayName = "oci-test-repo",
            StoragePrefix = $"r/{repositoryId:D}/",
            Enabled = true,
            CreatedAt = DateTime.UtcNow,
        });
        await db.SaveChangesAsync();
    }

    public async Task DisposeAsync()
    {
        NpgsqlConnection.ClearAllPools();
        await using var admin = new NpgsqlConnection(Admin); await admin.OpenAsync();
        await using var cmd = new NpgsqlCommand($"DROP DATABASE {database} WITH (FORCE)", admin); await cmd.ExecuteNonQueryAsync();
    }

    private sealed class CountingBlobReader : IObjectStreamReader
    {
        private readonly Dictionary<string, byte[]> blobs;
        public int TotalReads { get; private set; }
        public CountingBlobReader(Dictionary<string, byte[]> blobs) => this.blobs = blobs;
        public Task<Stream> OpenReadAsync(string oid, CancellationToken token)
        {
            TotalReads++;
            return Task.FromResult<Stream>(new MemoryStream(blobs[oid], writable: false));
        }
    }

    private static string HexSha256(byte[] bytes) => Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();

    [Fact]
    public async Task IncrementalCommitReusesUnchangedBucketsWithZeroBlobReads()
    {
        var aBytes = Encoding.UTF8.GetBytes("asset-a-v1");
        var bBytes = Encoding.UTF8.GetBytes("asset-b-v1");
        var bV2Bytes = Encoding.UTF8.GetBytes("asset-b-v2-updated");
        var aOid = HexSha256(aBytes);
        var bOid = HexSha256(bBytes);
        var bV2Oid = HexSha256(bV2Bytes);

        var blobs = new Dictionary<string, byte[]>
        {
            [aOid] = aBytes,
            [bOid] = bBytes,
            [bV2Oid] = bV2Bytes,
        };

        await using var db = Db();
        var service = new OciSourceService(db);

        var reader1 = new CountingBlobReader(blobs);
        var c1 = await service.RegisterManifestAsync(repositoryId, new OciManifestRequest(
            CommitSha: "1111111111111111111111111111111111111111",
            Os: "linux",
            Entries: new[]
            {
                new OciSourceEntry("Assets/a.bin", aOid, aBytes.Length, BucketKey: "base-a"),
                new OciSourceEntry("Assets/b.bin", bOid, bBytes.Length, BucketKey: "base-b"),
            }, Kind: OciSourceKinds.Source), reader1, default);

        Assert.Equal(2, reader1.TotalReads);
        Assert.All(c1.Layers, l => Assert.False(l.Reused));

        var reader2 = new CountingBlobReader(blobs);
        var c2 = await service.RegisterManifestAsync(repositoryId, new OciManifestRequest(
            CommitSha: "2222222222222222222222222222222222222222",
            Os: "linux",
            Entries: new[]
            {
                new OciSourceEntry("Assets/a.bin", aOid, aBytes.Length, BucketKey: "base-a"),
                new OciSourceEntry("Assets/b.bin", bV2Oid, bV2Bytes.Length, BucketKey: "base-b"),
            }, Kind: OciSourceKinds.Source), reader2, default);

        // Only base-b changed; base-a must be reused from PostgreSQL with ZERO S3 reads.
        Assert.Equal(1, reader2.TotalReads);
        var layerA = c2.Layers.Single(l => l.BucketKey == "base-a");
        var layerB = c2.Layers.Single(l => l.BucketKey == "base-b");
        Assert.True(layerA.Reused);
        Assert.False(layerB.Reused);
        Assert.Equal(c1.Layers.Single(l => l.BucketKey == "base-a").Digest, layerA.Digest);

        // Resolvable by both tag and digest, and config JSON is retrievable.
        var byTag = await service.GetManifestAsync(repositoryId, c2.Tag, default);
        var byDigest = await service.GetManifestAsync(repositoryId, c2.ManifestDigest, default);
        var configJson = await service.GetConfigJsonAsync(repositoryId, c2.ConfigDigest, default);
        Assert.NotNull(byTag);
        Assert.NotNull(byDigest);
        Assert.Equal(byTag.ManifestJson, byDigest.ManifestJson);
        Assert.Contains(layerA.Digest, configJson);
        Assert.Contains(layerB.Digest, configJson);
    }

    private sealed class BarrierBlobReader : IObjectStreamReader
    {
        private readonly Dictionary<string, byte[]> blobs;
        private readonly Barrier barrier;
        public BarrierBlobReader(Dictionary<string, byte[]> blobs, Barrier barrier) => (this.blobs, this.barrier) = (blobs, barrier);
        public async Task<Stream> OpenReadAsync(string oid, CancellationToken token)
        {
            // Both registrations have found no manifest before either one saves.
            await Task.Run(() => barrier.SignalAndWait(TimeSpan.FromSeconds(30)), token);
            return new MemoryStream(blobs[oid], writable: false);
        }
    }

    [Fact]
    public async Task TwoTargetsRegisteringTheSameCommitAtOnceBothGetTheManifest()
    {
        var bytes = Encoding.UTF8.GetBytes("asset-shared-by-two-targets");
        var oid = HexSha256(bytes);
        var blobs = new Dictionary<string, byte[]> { [oid] = bytes };
        using var barrier = new Barrier(2);
        OciManifestRequest Request() => new(
            CommitSha: "3333333333333333333333333333333333333333",
            Os: "linux",
            Entries: new[] { new OciSourceEntry("Assets/shared.bin", oid, bytes.Length, BucketKey: "base") },
            Kind: OciSourceKinds.Source);

        async Task<OciManifestResult> Register()
        {
            await using var db = Db();
            return await new OciSourceService(db).RegisterManifestAsync(repositoryId, Request(), new BarrierBlobReader(blobs, barrier), default);
        }

        var results = await Task.WhenAll(Task.Run(Register), Task.Run(Register));

        Assert.Equal(results[0].Tag, results[1].Tag);
        Assert.Equal(results[0].ManifestDigest, results[1].ManifestDigest);
        Assert.Equal(results[0].ConfigDigest, results[1].ConfigDigest);
        Assert.Equal(results[0].Layers.Select(l => l.Digest), results[1].Layers.Select(l => l.Digest));
        await using var check = Db();
        Assert.Equal(1, await check.OciManifests.CountAsync(x => x.RepositoryId == repositoryId));
    }
}
