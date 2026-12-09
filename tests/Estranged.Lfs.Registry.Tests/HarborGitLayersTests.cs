using Amazon.Runtime;
using Amazon.S3;
using Estranged.Lfs.Registry;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using System.Text;
using System.Text.Json;
using Xunit;

namespace Estranged.Lfs.Registry.Tests;

public sealed class HarborGitLayersTests
{
    [Fact]
    public async Task OnlyLinkedGitBlobsOfTheBoundRepositoryCanBeSigned()
    {
        var id = Guid.NewGuid();
        var name = "demo-build/source-" + id;
        var commit = new string('1', 40);
        var objects = new Dictionary<string, byte[]>();
        string Blob(byte[] data, string linkKind)
        {
            var digest = OciVirtualTar.Sha256Prefixed(data);
            var hash = digest[7..];
            objects[$"/harbor-registry/docker/registry/v2/blobs/sha256/{hash[..2]}/{hash}/data"] = data;
            objects[$"/harbor-registry/docker/registry/v2/repositories/{name}/{linkKind}/sha256/{hash}/link"] = Encoding.ASCII.GetBytes(digest);
            return digest;
        }
        var layer = Blob("git tar"u8.ToArray(), "_layers");
        var config = Blob(JsonSerializer.SerializeToUtf8Bytes(new { architecture = "amd64", os = "linux",
            rootfs = new { type = "layers", diff_ids = new[] { layer } } }), "_layers");
        var manifest = Blob(JsonSerializer.SerializeToUtf8Bytes(new {
            mediaType = OciVirtualTar.ManifestMediaType, annotations = new Dictionary<string, string> { ["org.opencontainers.image.revision"] = commit },
            config = new { mediaType = OciVirtualTar.ConfigMediaType, digest = config },
            layers = new[] { new { mediaType = OciVirtualTar.LayerMediaType, size = 7, digest = layer } }
        }), "_manifests/revisions");
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        await using var app = builder.Build();
        app.Run(async context => {
            if (!objects.TryGetValue(context.Request.Path.Value!, out var data))
            {
                context.Response.StatusCode = 404;
                return;
            }
            context.Response.ContentLength = data.Length;
            if (!HttpMethods.IsHead(context.Request.Method)) await context.Response.Body.WriteAsync(data);
        });
        await app.StartAsync();
        var endpoint = app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.Single();
        using var client = new AmazonS3Client(new BasicAWSCredentials("fixture", "fixture-secret"), new AmazonS3Config {
            ServiceURL = endpoint, ForcePathStyle = true, AuthenticationRegion = "us-east-1" });
        using var store = new HarborGitLayers(client, "harbor-registry", new() { [id] = name });
        var resolved = await store.Resolve(id, commit, manifest, default);
        Assert.Equal(layer, Assert.Single(resolved).Digest);
        var located = await store.Locate(id, layer, false, default);
        Assert.Equal(7, located!.Value.Size);
        Assert.Contains("Signature=", located.Value.Download, StringComparison.OrdinalIgnoreCase);
        Assert.Null((await store.Locate(id, layer, true, default))!.Value.Download);
        Assert.Null(await store.Locate(Guid.NewGuid(), layer, false, default));
        Assert.Null(await store.Resolve(Guid.NewGuid(), commit, manifest, default));
        objects.Remove($"/harbor-registry/docker/registry/v2/repositories/{name}/_layers/sha256/{layer[7..]}/link");
        Assert.Null(await store.Locate(id, layer, false, default));
        await Assert.ThrowsAsync<ArgumentException>(() => store.Resolve(id, commit, manifest, default));
    }
}
