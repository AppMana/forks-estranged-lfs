using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Amazon.S3;
using Amazon.S3.Model;
using Estranged.Lfs.Registry;
using Microsoft.EntityFrameworkCore;

// Links are Harbor Distribution's repository-scoped membership records.
// The global blobs tree alone cannot establish who may download a digest.
public sealed class HarborGitLayers
{
    readonly IAmazonS3 client;
    readonly string bucket;
    readonly Dictionary<Guid, string> repositories;
    readonly RepositoryDbContext db;
    readonly Principal buildController;
    const string Root = "docker/registry/v2";
    public HarborGitLayers(IAmazonS3 client, string bucket, Dictionary<Guid, string> repositories,
        RepositoryDbContext db = null, Principal buildController = null)
    {
        foreach (var (id, name) in repositories)
            if (!Regex.IsMatch(name, @"\A[a-z0-9][a-z0-9-]*-build/source-" + id.ToString("D") + @"\z"))
                throw new ArgumentException("Invalid repository binding for Harbor Git layers.");
        this.db = db;
        this.buildController = buildController;
        this.client = client;
        this.bucket = bucket;
        this.repositories = repositories;
    }

    static string Hash(string digest)
    {
        if (digest == null || !Regex.IsMatch(digest, @"\Asha256:[a-f0-9]{64}\z"))
            throw new ArgumentException("Expected an immutable sha256 digest.");
        return digest.Substring(7);
    }

    static string Blob(string hash) => $"{Root}/blobs/sha256/{hash.Substring(0, 2)}/{hash}/data";

    async Task<byte[]> Read(string key, int limit, CancellationToken token)
    {
        using var response = await client.GetObjectAsync(bucket, key, token);
        if (response.ContentLength < 0 || response.ContentLength > limit)
            throw new InvalidDataException("Invalid Harbor metadata size.");
        var bytes = new byte[checked((int)response.ContentLength)];
        await response.ResponseStream.ReadExactlyAsync(bytes, token);
        return bytes;
    }

    public static async Task<string[]> BuildRepositories(RepositoryDbContext db, Principal controller, Guid id, CancellationToken token)
    {
        var key = controller.Key;
        var subjects = await db.Grants.AsNoTracking()
            .Where(g => g.RepositoryId == id && g.ControllerKey == key && g.Issuer == controller.Issuer && g.Permission == 2)
            .Select(g => g.Subject).Distinct().ToListAsync(token);
        return subjects.Select(s => Regex.Match(s, @"\Asystem:serviceaccount:([a-z0-9][a-z0-9-]*-build):[a-z0-9][a-z0-9.-]*\z"))
            .Where(m => m.Success && m.Groups[1].Length <= 63)
            .Select(m => m.Groups[1].Value + "/source-" + id.ToString("D"))
            .Distinct(StringComparer.Ordinal).OrderBy(n => n, StringComparer.Ordinal).ToArray();
    }

    async Task<string> LinkedRepository(Guid id, string kind, string digest, CancellationToken token)
    {
        if (repositories.TryGetValue(id, out var configured) && await Linked(configured, kind, digest, token))
            return configured;
        if (buildController != null)
            foreach (var name in await BuildRepositories(db, buildController, id, token))
                if (name != configured && await Linked(name, kind, digest, token)) return name;
        return null;
    }

    async Task<bool> Linked(string name, string kind, string digest, CancellationToken token)
    {
        var hash = Hash(digest);
        try
        {
            var link = await Read($"{Root}/repositories/{name}/{kind}/sha256/{hash}/link", 71, token);
            return Encoding.ASCII.GetString(link) == digest;
        }
        catch (AmazonS3Exception e) when (e.StatusCode == HttpStatusCode.NotFound) { return false; }
    }

    async Task<JsonDocument> Document(string digest, CancellationToken token)
    {
        var bytes = await Read(Blob(Hash(digest)), 2 * 1024 * 1024, token);
        if (OciVirtualTar.Sha256Prefixed(bytes) != digest) throw new InvalidDataException("Harbor metadata digest mismatch.");
        return JsonDocument.Parse(bytes);
    }

    public async Task<OciLayerDescriptor[]> Resolve(Guid id, string commit, string digest, CancellationToken token, bool contentTimestamps = false)
    {
        var name = await LinkedRepository(id, "_manifests/revisions", digest, token);
        if (name == null) return null;
        using var manifest = await Document(digest, token);
        var root = manifest.RootElement;
        if (root.GetProperty("mediaType").GetString() != OciVirtualTar.ManifestMediaType ||
            root.GetProperty("annotations").GetProperty("org.opencontainers.image.revision").GetString() != commit)
            throw new ArgumentException("Harbor source manifest does not describe this commit.");
        if (contentTimestamps && root.GetProperty("annotations").GetProperty("com.appmana.source.git.format").GetString() != "2")
            throw new ArgumentException("Expected Git layers with content timestamps.");
        var config = root.GetProperty("config");
        var configDigest = config.GetProperty("digest").GetString();
        if (config.GetProperty("mediaType").GetString() != OciVirtualTar.ConfigMediaType ||
            !await Linked(name, "_layers", configDigest, token)) throw new ArgumentException("Invalid Git image config.");
        using var document = await Document(configDigest, token);
        var layers = root.GetProperty("layers").EnumerateArray().Select(layer => new OciLayerDescriptor(
            layer.GetProperty("mediaType").GetString(), layer.GetProperty("digest").GetString(),
            layer.GetProperty("size").GetInt64(), "git", true)).ToArray();
        var image = document.RootElement;
        var diffIds = image.GetProperty("rootfs").GetProperty("diff_ids").EnumerateArray().Select(d => d.GetString());
        if (image.GetProperty("os").GetString() != "linux" || image.GetProperty("architecture").GetString() != "amd64" ||
            layers.Any(l => l.MediaType != OciVirtualTar.LayerMediaType || l.Size < 0) ||
            !diffIds.SequenceEqual(layers.Select(l => l.Digest))) throw new ArgumentException("Expected uncompressed Linux Git layers.");
        foreach (var layer in layers)
            if (!await Linked(name, "_layers", layer.Digest, token)) throw new ArgumentException("Missing Git layer in Harbor repository.");
        return layers;
    }

    public async Task<(long Size, string Download)?> Locate(Guid id, string digest, bool head, CancellationToken token)
    {
        if (!Regex.IsMatch(digest, @"\Asha256:[a-f0-9]{64}\z") ||
            await LinkedRepository(id, "_layers", digest, token) == null) return null;
        var key = Blob(Hash(digest));
        var metadata = await client.GetObjectMetadataAsync(bucket, key, token);
        var url = head ? null : client.GetPreSignedURL(new GetPreSignedUrlRequest {
            BucketName = bucket, Key = key, Verb = HttpVerb.GET, Expires = DateTime.UtcNow.AddMinutes(10) });
        return (metadata.ContentLength, url);
    }

}
