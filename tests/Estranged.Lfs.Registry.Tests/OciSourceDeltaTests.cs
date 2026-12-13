using System.Formats.Tar;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Estranged.Lfs.Data;
using Estranged.Lfs.Registry;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using Xunit;

namespace Estranged.Lfs.Registry.Tests;

public sealed class OciSourceTreeTests
{
    private static OciSourceEntry File(string path, string content, string mode = "0644") =>
        new(path, Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(content))).ToLowerInvariant(), content.Length, mode);

    private static Dictionary<string, OciSourceEntry> Tree(params OciSourceEntry[] entries) =>
        entries.ToDictionary(e => e.Path, StringComparer.Ordinal);

    private static string[] Describe(IEnumerable<OciSourceEntry> layer) =>
        layer.Select(e => e.IsWhiteout ? "-" + e.Path : "+" + e.Path).OrderBy(s => s, StringComparer.Ordinal).ToArray();

    // The delta applied to the parent's tree gives exactly the child's tree.
    private static string[] DeltaRoundTrip(Dictionary<string, OciSourceEntry> parent, params OciSourceEntry[] child)
    {
        var delta = OciSourceTree.Delta(parent, child);
        var applied = new Dictionary<string, OciSourceEntry>(parent, StringComparer.Ordinal);
        OciSourceTree.Apply(applied, delta);
        Assert.Equal(child.OrderBy(e => e.Path, StringComparer.Ordinal), applied.Values.OrderBy(e => e.Path, StringComparer.Ordinal));
        return Describe(delta);
    }

    [Fact]
    public void AddedModifiedAndModeChangedFilesAreTheWholeDelta()
    {
        var parent = Tree(File("Assets/a.png", "a"), File("Assets/b.png", "b"), File("build.sh", "x"));
        Assert.Equal(new[] { "+Assets/b.png", "+Assets/c.png", "+build.sh" },
            DeltaRoundTrip(parent, File("Assets/a.png", "a"), File("Assets/b.png", "b2"), File("Assets/c.png", "c"), File("build.sh", "x", "0755")));
    }

    [Fact]
    public void AnUnchangedTreeHasAnEmptyDelta()
    {
        var parent = Tree(File("Assets/a.png", "a"));
        Assert.Empty(DeltaRoundTrip(parent, File("Assets/a.png", "a")));
    }

    [Fact]
    public void ADeletedFileIsWhitedOut()
    {
        var parent = Tree(File("Assets/a.png", "a"), File("Assets/b.png", "b"));
        Assert.Equal(new[] { "-Assets/b.png" }, DeltaRoundTrip(parent, File("Assets/a.png", "a")));
    }

    [Fact]
    public void ADeletedDirectoryIsOneWhiteout()
    {
        var parent = Tree(File("Assets/a.png", "a"), File("Assets/Old/x.png", "x"), File("Assets/Old/Deep/y.png", "y"));
        Assert.Equal(new[] { "-Assets/Old" }, DeltaRoundTrip(parent, File("Assets/a.png", "a")));
    }

    [Fact]
    public void AFileThatBecomesADirectoryNeedsNoWhiteout()
    {
        var parent = Tree(File("Assets/a.png", "a"), File("Assets/thing", "file"));
        Assert.Equal(new[] { "+Assets/thing/inner.png" }, DeltaRoundTrip(parent, File("Assets/a.png", "a"), File("Assets/thing/inner.png", "i")));
    }

    [Fact]
    public void ADirectoryThatBecomesAFileHidesItsOldContentsWithoutWhiteouts()
    {
        var parent = Tree(File("Assets/a.png", "a"), File("Assets/thing/x.png", "x"), File("Assets/thing/y.png", "y"));
        Assert.Equal(new[] { "+Assets/thing" }, DeltaRoundTrip(parent, File("Assets/a.png", "a"), File("Assets/thing", "file")));
    }

    [Fact]
    public void AReplacedDirectoryIsMarkedOpaqueInsteadOfWhitingOutEachOldFile()
    {
        var parent = Tree(File("Assets/a.png", "a"), File("Assets/Gen/1.bin", "1"), File("Assets/Gen/2.bin", "2"), File("Assets/Gen/3.bin", "3"));
        Assert.Equal(new[] { "+Assets/Gen/1.bin", "+Assets/Gen/4.bin", "-Assets/Gen/" + OciSourceTree.OpaqueMarker },
            DeltaRoundTrip(parent, File("Assets/a.png", "a"), File("Assets/Gen/1.bin", "1-new"), File("Assets/Gen/4.bin", "4")));
    }

    [Fact]
    public void ADirectoryThatKeepsAFileIsNotOpaque()
    {
        var parent = Tree(File("Assets/Gen/1.bin", "1"), File("Assets/Gen/2.bin", "2"));
        Assert.Equal(new[] { "+Assets/Gen/3.bin", "-Assets/Gen/2.bin" },
            DeltaRoundTrip(parent, File("Assets/Gen/1.bin", "1"), File("Assets/Gen/3.bin", "3")));
    }

    [Fact]
    public async Task TheOpaqueMarkerIsTheOverlayOpaqueWhiteout()
    {
        var entries = new[] { new OciSourceEntry("Assets/Gen/" + OciSourceTree.OpaqueMarker, null, 0, IsWhiteout: true) };
        await using var layer = new MemoryStream();
        await OciVirtualTar.WriteLayerAsync(entries, "linux", null, layer, default);
        layer.Position = 0;
        var names = new List<string>();
        await using var reader = new TarReader(layer);
        while (await reader.GetNextEntryAsync() is { } entry) names.Add(entry.Name);
        Assert.Contains("Assets/Gen/.wh..wh..opq", names);
    }

    [Theory]
    [InlineData(".wh.secret")]
    [InlineData("Assets/.wh.old.png")]
    [InlineData("Assets/.wh..wh..opq")]
    public void RejectsRepositoryFilesThatOverlayWouldReadAsWhiteouts(string path)
    {
        Assert.Throws<ArgumentException>(() => OciSourceTree.ValidateRequestEntry(File(path, "x")));
    }

    [Fact]
    public void RejectsWhiteoutsFromProducers()
    {
        Assert.Throws<ArgumentException>(() => OciSourceTree.ValidateRequestEntry(new OciSourceEntry("Assets/a.png", null, 0, IsWhiteout: true)));
    }
}

public sealed class OciSourceDeltaPostgresTests : IAsyncLifetime
{
    string connection;
    readonly string database = "lfs_oci_delta_" + Guid.NewGuid().ToString("N");
    readonly Guid repositoryId = Guid.NewGuid();
    readonly Dictionary<string, byte[]> blobs = new(StringComparer.Ordinal);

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
        db.Repositories.Add(new LfsRepository { Id = repositoryId, DisplayName = "oci-delta", StoragePrefix = $"r/{repositoryId:D}/", Enabled = true, CreatedAt = DateTime.UtcNow });
        await db.SaveChangesAsync();
    }

    public async Task DisposeAsync()
    {
        NpgsqlConnection.ClearAllPools();
        await using var admin = new NpgsqlConnection(Admin); await admin.OpenAsync();
        await using var cmd = new NpgsqlCommand($"DROP DATABASE {database} WITH (FORCE)", admin); await cmd.ExecuteNonQueryAsync();
    }

    private sealed class Reader : IObjectStreamReader
    {
        private readonly Dictionary<string, byte[]> blobs;
        public Reader(Dictionary<string, byte[]> blobs) => this.blobs = blobs;
        public Task<Stream> OpenReadAsync(string oid, CancellationToken token) => Task.FromResult<Stream>(new MemoryStream(blobs[oid], writable: false));
    }

    private OciSourceEntry File(string path, string content)
    {
        var bytes = Encoding.UTF8.GetBytes(content);
        var oid = Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();
        blobs[oid] = bytes;
        return new OciSourceEntry(path, oid, bytes.Length);
    }

    private static string Commit(char c) => new(c, 40);

    private Task<OciManifestResult> Register(OciSourceService service, char commit, char? parent, OciSourceEntry[] entries, string kind = OciSourceKinds.Source, bool contentTimestamps = false) =>
        service.RegisterManifestAsync(repositoryId, new OciManifestRequest(Commit(commit), "linux", entries, BucketCount: 4,
            ParentCommit: parent is { } p ? Commit(p) : null, Kind: kind, ContentTimestamps: contentTimestamps), new Reader(blobs), default);

    private OciSourceEntry[] BaseTree() => new[]
    {
        File("Assets/a.png", "a"), File("Assets/b.png", "b"), File("Assets/c.png", "c"),
        File("Assets/Old/x.png", "x"), File("Packages/manifest.json", "{}"), File("ProjectSettings/ProjectVersion.txt", "6000.3"),
    };

    [Fact]
    public async Task ADeltaCommitKeepsEveryParentLayerAndAppendsOneLayerOfItsChanges()
    {
        await using var db = Db();
        var service = new OciSourceService(db);
        var baseTree = BaseTree();
        var parent = await Register(service, '1', null, baseTree);
        var child = await Register(service, '2', '1', new[] { baseTree[0], File("Assets/b.png", "b2"), baseTree[2], baseTree[4], baseTree[5], File("Assets/d.png", "d") });

        Assert.Equal(parent.Layers.Select(l => l.Digest), child.Layers.Take(parent.Layers.Length).Select(l => l.Digest));
        Assert.Equal(parent.Layers.Length + 1, child.Layers.Length);
        Assert.All(child.Layers.Take(parent.Layers.Length), l => Assert.True(l.Reused));
        var top = await service.GetLayerAsync(repositoryId, child.Layers[^1].Digest, default);
        Assert.Equal(new[] { "+Assets/b.png", "+Assets/d.png", "-Assets/Old" },
            OciVirtualTar.DeserializeEntries(top.EntriesJson).Select(e => (e.IsWhiteout ? "-" : "+") + e.Path).OrderBy(s => s, StringComparer.Ordinal));
        var labels = JsonDocument.Parse(await service.GetConfigJsonAsync(repositoryId, child.ConfigDigest, default)).RootElement.GetProperty("config").GetProperty("Labels");
        Assert.Equal("1", labels.GetProperty(OciSourceLabels.DeltaDepth).GetString());
        Assert.Equal(parent.Layers.Length.ToString(), labels.GetProperty(OciSourceLabels.BaseLayers).GetString());
    }

    private async Task<string> ServedDigest(OciSourceLayer layer)
    {
        await using var output = new MemoryStream();
        await OciVirtualTar.WriteLayerAsync(OciVirtualTar.DeserializeEntries(layer.EntriesJson), layer.Os, new Reader(blobs), output, default, layer.TarFormat);
        return OciVirtualTar.Sha256Prefixed(output.ToArray());
    }

    // Each layer is served in the format it was registered in, so switching the format changes no existing digest.
    [Fact]
    public async Task ALayerIsServedInTheTarFormatItWasRegisteredIn()
    {
        await using var db = Db();
        var tree = BaseTree().Append(File("Assets/big.bin", new string('z', 3 * 4096 + 5))).ToArray();
        var legacy = await Register(new OciSourceService(db), '1', null, tree);
        var aligned = new OciSourceService(db, new OciSourcePolicy(TarFormat: OciTarFormat.Aligned));
        var child = await Register(aligned, '2', '1', tree.Append(File("Assets/new.bin", new string('y', 5000))).ToArray());
        var rebaked = await Register(aligned, '3', null, tree);

        Assert.Equal(legacy.Layers.Select(l => l.Digest), child.Layers.Take(legacy.Layers.Length).Select(l => l.Digest));
        Assert.Empty(rebaked.Layers.Select(l => l.Digest).Intersect(legacy.Layers.Select(l => l.Digest)));
        foreach (var descriptor in child.Layers.Concat(rebaked.Layers))
        {
            var layer = await aligned.GetLayerAsync(repositoryId, descriptor.Digest, default);
            var expected = legacy.Layers.Any(l => l.Digest == descriptor.Digest) ? OciTarFormat.Legacy : OciTarFormat.Aligned;
            Assert.Equal(expected, layer.TarFormat);
            Assert.Equal(layer.Digest, await ServedDigest(layer));
        }
    }

    [Fact]
    public async Task ACommitWhoseParentHasNoManifestIsBaked()
    {
        await using var db = Db();
        var service = new OciSourceService(db);
        var tree = BaseTree();
        var baked = await Register(service, '1', null, tree);
        var orphan = await Register(service, '2', '9', tree);
        Assert.Equal(baked.Layers.Select(l => l.Digest), orphan.Layers.Select(l => l.Digest));
    }

    [Fact]
    public async Task BakingIsDeterministicSoBranchesThatBakeTheSameTreeShareLayers()
    {
        await using var db = Db();
        var service = new OciSourceService(db, new OciSourcePolicy(MaxDeltaDepth: 1, MaxDeltaFraction: 1000));
        var tree = BaseTree();
        await Register(service, '1', null, tree);
        await Register(service, '2', '1', tree.Append(File("Assets/e.png", "e")).ToArray());
        var third = tree.Append(File("Assets/e.png", "e")).Append(File("Assets/f.png", "f")).ToArray();
        var rebaked = await Register(service, '3', '2', third);
        var fresh = await Register(service, '4', null, third);
        Assert.Equal(fresh.Layers.Select(l => l.Digest), rebaked.Layers.Select(l => l.Digest));
        var labels = JsonDocument.Parse(await service.GetConfigJsonAsync(repositoryId, rebaked.ConfigDigest, default)).RootElement.GetProperty("config").GetProperty("Labels");
        Assert.Equal("0", labels.GetProperty(OciSourceLabels.DeltaDepth).GetString());
    }

    [Fact]
    public async Task DeltasPastTheDepthLimitRebake()
    {
        await using var db = Db();
        var service = new OciSourceService(db, new OciSourcePolicy(MaxDeltaDepth: 2, MaxDeltaFraction: 1000));
        var tree = BaseTree().ToList();
        var layers = new List<int> { (await Register(service, '1', null, tree.ToArray())).Layers.Length };
        foreach (var (commit, parent) in new[] { ('2', '1'), ('3', '2'), ('4', '3') })
        {
            tree.Add(File($"Assets/n{commit}.png", commit.ToString()));
            layers.Add((await Register(service, commit, parent, tree.ToArray())).Layers.Length);
        }
        Assert.Equal(layers[0] + 1, layers[1]);
        Assert.Equal(layers[0] + 2, layers[2]);
        Assert.True(layers[3] <= 4, $"commit 4 should rebake into at most 4 buckets, has {layers[3]} layers");
    }

    [Fact]
    public async Task DeltasPastTheByteFractionOfTheBaseRebake()
    {
        await using var db = Db();
        var service = new OciSourceService(db, new OciSourcePolicy(MaxDeltaDepth: 32, MaxDeltaFraction: 0.5));
        var tree = BaseTree();
        await Register(service, '1', null, tree);
        var big = await Register(service, '2', '1', tree.Append(File("Assets/huge.bin", new string('h', 200000))).ToArray());
        Assert.True(big.Layers.Length <= 4, $"a delta larger than half the base should rebake, has {big.Layers.Length} layers");
        Assert.DoesNotContain(big.Layers, l => l.BucketKey == OciSourceTree.DeltaBucket);
    }

    [Fact]
    public async Task TwoBranchesFromOneCommitShareEveryLayerUpToTheirForkPoint()
    {
        await using var db = Db();
        var service = new OciSourceService(db);
        var tree = BaseTree();
        await Register(service, '1', null, tree);
        var fork = await Register(service, '2', '1', tree.Append(File("Assets/fork.png", "f")).ToArray());
        var main = await Register(service, '3', '2', tree.Append(File("Assets/fork.png", "f")).Append(File("Assets/main.png", "m")).ToArray());
        var topic = await Register(service, '4', '2', tree.Append(File("Assets/fork.png", "f")).Append(File("Assets/topic.png", "t")).ToArray());
        Assert.Equal(fork.Layers.Select(l => l.Digest), main.Layers.Take(fork.Layers.Length).Select(l => l.Digest));
        Assert.Equal(fork.Layers.Select(l => l.Digest), topic.Layers.Take(fork.Layers.Length).Select(l => l.Digest));
        Assert.NotEqual(main.Layers[^1].Digest, topic.Layers[^1].Digest);
    }

    [Fact]
    public async Task ReRegisteringACommitKeepsItsManifest()
    {
        await using var db = Db();
        var service = new OciSourceService(db);
        var tree = BaseTree();
        await Register(service, '1', null, tree);
        var delta = await Register(service, '2', '1', tree.Append(File("Assets/z.png", "z")).ToArray());
        var again = await Register(service, '2', null, tree.Append(File("Assets/z.png", "z")).ToArray());
        Assert.Equal(delta.ManifestDigest, again.ManifestDigest);
        Assert.All(again.Layers, l => Assert.True(l.Reused));
        await Assert.ThrowsAsync<OciManifestConflictException>(() => Register(service, '2', null, tree));
        Assert.Equal(delta.ManifestDigest, (await service.GetManifestAsync(repositoryId, delta.Tag, default)).Digest);
        Assert.NotNull(await service.GetManifestAsync(repositoryId, delta.ManifestDigest, default));
    }

    [Fact]
    public async Task ComposedSourceKeepsVirtualObjectsBelowTheHarborLayers()
    {
        await using var db = Db();
        var service = new OciSourceService(db);
        var tree = BaseTree();
        var lfs = await Register(service, '1', null, tree, OciSourceKinds.Lfs);
        foreach (var layer in lfs.Layers)
            Assert.Equal(OciTarFormat.Aligned, (await service.GetLayerAsync(repositoryId, layer.Digest, default)).TarFormat);
        var child = await Register(service, '2', '1', tree.Append(File("asset", "a")).ToArray(), OciSourceKinds.Lfs);
        Assert.Equal(lfs.Layers.Select(l => l.Digest), child.Layers.Take(lfs.Layers.Length).Select(l => l.Digest));
        var git = new OciLayerDescriptor(OciVirtualTar.LayerMediaType, "sha256:" + new string('a', 64), 1024, "git", true);
        var image = await service.ComposeLinuxAsync(repositoryId, Commit('2'), new[] { git }, default);
        using var config = JsonDocument.Parse(image.ConfigJson);
        var ids = config.RootElement.GetProperty("rootfs").GetProperty("diff_ids").EnumerateArray().Select(l => l.GetString());
        Assert.Equal(child.Layers.Select(l => l.Digest).Append(git.Digest), ids);
        Assert.Equal(image.Digest, (await service.ComposeLinuxAsync(repositoryId, Commit('2'), new[] { git }, default)).Digest);
        await Assert.ThrowsAsync<OciManifestConflictException>(() => service.ComposeLinuxAsync(repositoryId, Commit('2'), Array.Empty<OciLayerDescriptor>(), default));
        Assert.Null(await service.GetLayerAsync(repositoryId, git.Digest, default));
        var empty = await Register(service, '3', null, Array.Empty<OciSourceEntry>(), OciSourceKinds.Lfs);
        Assert.Empty(empty.Layers);
    }

    [Fact]
    public void ComposedLayerCapFitsContainerdMountDataInOnePage()
    {
        // Writable overlay view at the cap: absolute workdir/upperdir under a
        // 128-byte snapshotter root, 20-digit snapshot IDs, compacted lowerdirs.
        var root = new string('r', 128);
        var id = new string('9', 20);
        string Data(int layers) => string.Join(",",
            $"workdir={root}/snapshots/{id}/work", $"upperdir={root}/snapshots/{id}/fs",
            "lowerdir=" + string.Join(":", Enumerable.Repeat($"{id}/fs", layers)), "index=off", "userxattr");
        Assert.True(Data(OciSourceService.MaxComposedLayers).Length <= 4096);
        Assert.True(Data(OciSourceService.MaxComposedLayers + 1).Length > 4096);
    }

    [Fact]
    public async Task CompositionBeyondTheMountDataBudgetIsRefused()
    {
        await using var db = Db();
        var service = new OciSourceService(db);
        var lfs = await Register(service, '1', null, BaseTree(), OciSourceKinds.Lfs);
        OciLayerDescriptor[] Git(int count) => Enumerable.Range(0, count).Select(i =>
            new OciLayerDescriptor(OciVirtualTar.LayerMediaType, "sha256:" + i.ToString("x64"), 1024, "git", true)).ToArray();
        var room = OciSourceService.MaxComposedLayers - lfs.Layers.Length;
        await Assert.ThrowsAsync<ArgumentException>(() => service.ComposeLinuxAsync(repositoryId, Commit('1'), Git(room + 1), default));
        var image = await service.ComposeLinuxAsync(repositoryId, Commit('1'), Git(room), default);
        using var config = JsonDocument.Parse(image.ConfigJson);
        Assert.Equal(OciSourceService.MaxComposedLayers, config.RootElement.GetProperty("rootfs").GetProperty("diff_ids").GetArrayLength());
    }

    [Fact]
    public async Task TimestampedCompositionsCoexistWithEarlierImagesOfTheSameCommit()
    {
        await using var db = Db();
        var service = new OciSourceService(db);
        var tree = BaseTree();
        var git = Array.Empty<OciLayerDescriptor>();
        var old = await Register(service, '1', null, tree, OciSourceKinds.Lfs);
        var oldImage = await service.ComposeLinuxAsync(repositoryId, Commit('1'), git, default);
        var seed = await Register(service, '1', null, tree, OciSourceKinds.Lfs, true);
        var image = await service.ComposeLinuxAsync(repositoryId, Commit('1'), git, default, true);
        Assert.Equal(Commit('1') + "-linux-composed-v2", image.Tag);
        Assert.NotEqual(old.ManifestDigest, seed.ManifestDigest);
        Assert.NotEqual(oldImage.Digest, image.Digest);
        Assert.Equal(oldImage.Digest, (await service.GetManifestAsync(repositoryId, oldImage.Tag, default)).Digest);
        var child = await Register(service, '2', '1', tree, OciSourceKinds.Lfs, true);
        Assert.Equal(seed.Layers.Select(l => l.Digest), child.Layers.Select(l => l.Digest));
    }

    [Fact]
    public async Task LfsAndSourceManifestsOfOneCommitHaveTheirOwnTags()
    {
        await using var db = Db();
        var service = new OciSourceService(db);
        var tree = BaseTree();
        var source = await Register(service, '1', null, tree);
        var lfs = await Register(service, '1', null, new[] { tree[0] }, OciSourceKinds.Lfs);
        Assert.Equal(Commit('1') + "-linux", source.Tag);
        Assert.Equal(Commit('1') + "-linux-lfs", lfs.Tag);
        Assert.Equal(source.ManifestDigest, (await service.GetManifestAsync(repositoryId, source.Tag, default)).Digest);
        await Assert.ThrowsAsync<ArgumentException>(() => Register(service, '1', null, tree, kind: null));
    }
}
