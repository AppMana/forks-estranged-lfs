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

// Links are Harbor Distribution's repository-scoped membership records.
// The global blobs tree alone cannot establish who may download a digest.
public sealed class HarborGitLayers : IDisposable
{
    readonly IAmazonS3 client;
    readonly string bucket;
    readonly Dictionary<Guid, string> repositories;
    const string Root = "docker/registry/v2";
    public HarborGitLayers(IAmazonS3 client, string bucket, Dictionary<Guid, string> repositories)
    {
        foreach (var (id, name) in repositories)
            if (!Regex.IsMatch(name, @"\A[a-z0-9][a-z0-9-]*-build/source-" + id.ToString("D") + @"\z"))
                throw new ArgumentException("Invalid repository binding for Harbor Git layers.");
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

    async Task<bool> Linked(Guid id, string kind, string digest, CancellationToken token)
    {
        var hash = Hash(digest);
        if (!repositories.TryGetValue(id, out var name)) return false;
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

    public async Task<OciLayerDescriptor[]> Resolve(Guid id, string commit, string digest, CancellationToken token)
    {
        if (!await Linked(id, "_manifests/revisions", digest, token)) return null;
        using var manifest = await Document(digest, token);
        var root = manifest.RootElement;
        if (root.GetProperty("mediaType").GetString() != OciVirtualTar.ManifestMediaType ||
            root.GetProperty("annotations").GetProperty("org.opencontainers.image.revision").GetString() != commit)
            throw new ArgumentException("Harbor source manifest does not describe this commit.");
        var config = root.GetProperty("config");
        var configDigest = config.GetProperty("digest").GetString();
        if (config.GetProperty("mediaType").GetString() != OciVirtualTar.ConfigMediaType ||
            !await Linked(id, "_layers", configDigest, token)) throw new ArgumentException("Invalid Git image config.");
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
            if (!await Linked(id, "_layers", layer.Digest, token)) throw new ArgumentException("Missing Git layer in Harbor repository.");
        return layers;
    }

    public async Task<(long Size, string Download)?> Locate(Guid id, string digest, bool head, CancellationToken token)
    {
        if (!repositories.ContainsKey(id) || !Regex.IsMatch(digest, @"\Asha256:[a-f0-9]{64}\z") ||
            !await Linked(id, "_layers", digest, token)) return null;
        var key = Blob(Hash(digest));
        var metadata = await client.GetObjectMetadataAsync(bucket, key, token);
        var url = head ? null : client.GetPreSignedURL(new GetPreSignedUrlRequest {
            BucketName = bucket, Key = key, Verb = HttpVerb.GET, Expires = DateTime.UtcNow.AddMinutes(10) });
        return (metadata.ContentLength, url);
    }

    public void Dispose() => client.Dispose();
}
