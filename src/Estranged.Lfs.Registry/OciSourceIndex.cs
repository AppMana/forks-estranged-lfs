using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Formats.Tar;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Estranged.Lfs.Data;
using Microsoft.EntityFrameworkCore;

namespace Estranged.Lfs.Registry
{
    public sealed class OciSourceLayer
    {
        public Guid RepositoryId { get; set; }
        public string Digest { get; set; }
        public string Os { get; set; }
        public string BucketKey { get; set; }
        public string EntriesHash { get; set; }
        public long Size { get; set; }
        public string MediaType { get; set; }
        public string EntriesJson { get; set; }
        public DateTime CreatedAt { get; set; }
    }

    public sealed class OciSourceManifest
    {
        public Guid RepositoryId { get; set; }
        public string Tag { get; set; }
        public string CommitSha { get; set; }
        public string Os { get; set; }
        public string Digest { get; set; }
        public string ConfigDigest { get; set; }
        public string ConfigJson { get; set; }
        public string ManifestJson { get; set; }
        public DateTime CreatedAt { get; set; }
    }

    public sealed record OciSourceEntry(
        string Path,
        string Oid,
        long Size,
        string Mode = "0644",
        bool IsWhiteout = false,
        string BucketKey = null);

    public sealed record OciManifestRequest(
        string CommitSha,
        string Os,
        OciSourceEntry[] Entries,
        int BucketCount = 16);

    public sealed record OciLayerDescriptor(
        string MediaType,
        string Digest,
        long Size,
        string BucketKey,
        bool Reused);

    public sealed record OciManifestResult(
        string Tag,
        string ManifestDigest,
        string ConfigDigest,
        OciLayerDescriptor[] Layers);

    public static class OciVirtualTar
    {
        public const string LayerMediaType = "application/vnd.oci.image.layer.v1.tar";
        public const string ManifestMediaType = "application/vnd.oci.image.manifest.v1+json";
        public const string ConfigMediaType = "application/vnd.oci.image.config.v1+json";

        private static readonly JsonSerializerOptions CanonicalJsonOptions = new()
        {
            PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
            WriteIndented = false,
        };

        public static string NormalizeOs(string os)
        {
            if (string.Equals(os, "linux", StringComparison.OrdinalIgnoreCase)) return "linux";
            if (string.Equals(os, "windows", StringComparison.OrdinalIgnoreCase)) return "windows";
            throw new ArgumentException("OS must be 'linux' or 'windows'.", nameof(os));
        }

        public static string NormalizeRelativePath(string path)
        {
            if (string.IsNullOrWhiteSpace(path)) throw new ArgumentException("Entry path is required.", nameof(path));
            if (path.IndexOf('\0') >= 0) throw new ArgumentException("Entry path contains NUL.", nameof(path));
            var normalized = path.Replace('\\', '/').Trim();
            while (normalized.StartsWith("./", StringComparison.Ordinal)) normalized = normalized[2..];
            if (normalized.StartsWith("/", StringComparison.Ordinal) || normalized.EndsWith("/", StringComparison.Ordinal))
                throw new ArgumentException($"Entry path must be relative to repository root: {path}", nameof(path));
            if (normalized.Length >= 2 && normalized[1] == ':')
                throw new ArgumentException($"Entry path must not contain drive letters: {path}", nameof(path));
            var segments = normalized.Split('/');
            foreach (var seg in segments)
            {
                if (seg.Length == 0 || seg == "." || seg == "..")
                    throw new ArgumentException($"Entry path contains invalid segment: {path}", nameof(path));
            }
            return string.Join('/', segments);
        }

        public static void ValidateOid(string oid)
        {
            if (oid == null || oid.Length != 64 || oid.Any(c => !(c >= '0' && c <= '9' || c >= 'a' && c <= 'f')))
                throw new ArgumentException("LFS OID must be a 64-character lowercase SHA-256 hex digest.", nameof(oid));
        }

        public static string FormatTarEntryPath(string normalizedRelativePath, string os, bool isWhiteout)
        {
            var path = normalizedRelativePath;
            if (isWhiteout)
            {
                var slash = path.LastIndexOf('/');
                path = slash < 0 ? $".wh.{path}" : $"{path[..(slash + 1)]}.wh.{path[(slash + 1)..]}";
            }
            return os == "windows" ? $"Files/{path}" : path;
        }

        public static string AssignBucket(string normalizedPath, int bucketCount)
        {
            if (bucketCount < 1 || bucketCount > 64)
                throw new ArgumentOutOfRangeException(nameof(bucketCount), "BucketCount must be between 1 and 64.");
            var hash = SHA256.HashData(Encoding.UTF8.GetBytes(normalizedPath));
            var bucket = hash[0] % bucketCount;
            return $"bucket-{bucket:D2}";
        }

        public static UnixFileMode ParseUnixMode(string mode)
        {
            if (string.IsNullOrWhiteSpace(mode)) return (UnixFileMode)0x1A4; // 0644
            var trimmed = mode.Trim();
            int octal = Convert.ToInt32(trimmed, 8);
            return (UnixFileMode)(octal & 0x1FF);
        }

        public static string CanonicalEntriesJson(IEnumerable<OciSourceEntry> entries)
        {
            var ordered = entries
                .OrderBy(e => e.Path, StringComparer.Ordinal)
                .ThenBy(e => e.IsWhiteout)
                .ToArray();
            return JsonSerializer.Serialize(ordered, CanonicalJsonOptions);
        }

        public static OciSourceEntry[] DeserializeEntries(string entriesJson) =>
            JsonSerializer.Deserialize<OciSourceEntry[]>(entriesJson, CanonicalJsonOptions) ?? Array.Empty<OciSourceEntry>();

        public static string Sha256Prefixed(byte[] bytes) =>
            "sha256:" + Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();

        public static string Sha256Prefixed(string utf8) => Sha256Prefixed(Encoding.UTF8.GetBytes(utf8));

        public static async Task WriteLayerAsync(
            IReadOnlyList<OciSourceEntry> entries,
            string os,
            IObjectStreamReader blobs,
            Stream output,
            CancellationToken token)
        {
            var normalizedOs = NormalizeOs(os);
            var ordered = entries
                .OrderBy(e => e.Path, StringComparer.Ordinal)
                .ThenBy(e => e.IsWhiteout)
                .ToArray();

            var deterministicPax = new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["mtime"] = "0",
                ["atime"] = "0",
                ["ctime"] = "0",
            };

            await using var writer = new TarWriter(output, TarEntryFormat.Pax, leaveOpen: true);
            var emittedDirs = new HashSet<string>(StringComparer.Ordinal);
            foreach (var entry in ordered)
            {
                var relPath = NormalizeRelativePath(entry.Path);
                var tarName = FormatTarEntryPath(relPath, normalizedOs, entry.IsWhiteout);
                // Windows CimFS requires parent directory entries to exist before files under them.
                var slashIdx = tarName.IndexOf('/');
                while (slashIdx > 0)
                {
                    var dirName = tarName[..(slashIdx + 1)];
                    if (emittedDirs.Add(dirName))
                    {
                        var dirEntry = new PaxTarEntry(TarEntryType.Directory, dirName, deterministicPax)
                        {
                            ModificationTime = DateTimeOffset.UnixEpoch,
                            Uid = 0,
                            Gid = 0,
                            UserName = string.Empty,
                            GroupName = string.Empty,
                            Mode = (UnixFileMode)0x1ED, // 0755
                        };
                        await writer.WriteEntryAsync(dirEntry, token).ConfigureAwait(false);
                    }
                    slashIdx = tarName.IndexOf('/', slashIdx + 1);
                }
                var tarEntry = new PaxTarEntry(TarEntryType.RegularFile, tarName, deterministicPax)
                {
                    ModificationTime = DateTimeOffset.UnixEpoch,
                    Uid = 0,
                    Gid = 0,
                    UserName = string.Empty,
                    GroupName = string.Empty,
                    Mode = entry.IsWhiteout ? (UnixFileMode)0x1A4 : ParseUnixMode(entry.Mode),
                };

                if (entry.IsWhiteout)
                {
                    tarEntry.DataStream = Stream.Null;
                    await writer.WriteEntryAsync(tarEntry, token).ConfigureAwait(false);
                }
                else
                {
                    ValidateOid(entry.Oid);
                    await using var blobStream = await blobs.OpenReadAsync(entry.Oid, token).ConfigureAwait(false);
                    tarEntry.DataStream = new DeclaredLengthStream(blobStream, entry.Size, relPath);
                    await writer.WriteEntryAsync(tarEntry, token).ConfigureAwait(false);
                }
            }
        }

        public static async Task<(string Digest, long Size)> ComputeLayerDigestAndSizeAsync(
            IReadOnlyList<OciSourceEntry> entries,
            string os,
            IObjectStreamReader blobs,
            CancellationToken token)
        {
            await using var sink = new HashingNullStream();
            await WriteLayerAsync(entries, os, blobs, sink, token).ConfigureAwait(false);
            return (sink.GetSha256Digest(), sink.BytesWritten);
        }

        /// <summary>
        /// Presents a forward-only blob as a stream of its manifest size, so the tar header is written before
        /// the data without buffering, and fails when storage holds a different number of bytes.
        /// </summary>
        private sealed class DeclaredLengthStream : Stream
        {
            private readonly Stream inner;
            private readonly long length;
            private readonly string path;
            private long position;

            public DeclaredLengthStream(Stream inner, long length, string path)
            {
                if (length < 0) throw new InvalidDataException($"Entry '{path}' declares a negative size.");
                this.inner = inner;
                this.length = length;
                this.path = path;
                if (length == 0) RequireEnd();
            }

            public override bool CanRead => true;
            public override bool CanSeek => true;
            public override bool CanWrite => false;
            public override long Length => length;

            public override long Position
            {
                get => position;
                set => Seek(value, SeekOrigin.Begin);
            }

            public override long Seek(long offset, SeekOrigin origin)
            {
                var target = origin switch
                {
                    SeekOrigin.Begin => offset,
                    SeekOrigin.Current => position + offset,
                    SeekOrigin.End => length + offset,
                    _ => throw new ArgumentOutOfRangeException(nameof(origin)),
                };
                if (target != position) throw new NotSupportedException("Blob streams are read forward only.");
                return position;
            }

            public override int Read(byte[] buffer, int offset, int count) => Read(buffer.AsSpan(offset, count));

            public override int Read(Span<byte> buffer)
            {
                var remaining = length - position;
                if (remaining == 0 || buffer.Length == 0) return 0;
                var read = inner.Read(buffer[..(int)Math.Min(buffer.Length, remaining)]);
                return Advance(read);
            }

            public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
                ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

            public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
            {
                var remaining = length - position;
                if (remaining == 0 || buffer.Length == 0) return 0;
                var read = await inner.ReadAsync(buffer[..(int)Math.Min(buffer.Length, remaining)], cancellationToken).ConfigureAwait(false);
                if (read == 0) throw Mismatch("fewer");
                position += read;
                if (position == length && await inner.ReadAsync(new byte[1], cancellationToken).ConfigureAwait(false) != 0)
                    throw Mismatch("more");
                return read;
            }

            private int Advance(int read)
            {
                if (read == 0) throw Mismatch("fewer");
                position += read;
                if (position == length) RequireEnd();
                return read;
            }

            private void RequireEnd()
            {
                if (inner.Read(new byte[1]) != 0) throw Mismatch("more");
            }

            private InvalidDataException Mismatch(string relation) =>
                new($"Stored object for '{path}' holds {relation} bytes than its declared size {length}.");

            public override void Flush() { }
            public override void SetLength(long value) => throw new NotSupportedException();
            public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        }

        private sealed class HashingNullStream : Stream
        {
            private readonly IncrementalHash hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            public long BytesWritten { get; private set; }

            public override bool CanRead => false;
            public override bool CanSeek => false;
            public override bool CanWrite => true;
            public override long Length => BytesWritten;
            public override long Position { get => BytesWritten; set => throw new NotSupportedException(); }
            public override void Flush() { }
            public override Task FlushAsync(CancellationToken cancellationToken) => Task.CompletedTask;
            public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
            public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
            public override void SetLength(long value) => throw new NotSupportedException();

            public override void Write(byte[] buffer, int offset, int count)
            {
                hash.AppendData(buffer, offset, count);
                BytesWritten += count;
            }

            public override void Write(ReadOnlySpan<byte> buffer)
            {
                hash.AppendData(buffer);
                BytesWritten += buffer.Length;
            }

            public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
            {
                hash.AppendData(buffer.Span);
                BytesWritten += buffer.Length;
                return ValueTask.CompletedTask;
            }

            public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
            {
                hash.AppendData(buffer, offset, count);
                BytesWritten += count;
                return Task.CompletedTask;
            }

            public string GetSha256Digest() =>
                "sha256:" + Convert.ToHexString(hash.GetHashAndReset()).ToLowerInvariant();

            protected override void Dispose(bool disposing)
            {
                if (disposing) hash.Dispose();
                base.Dispose(disposing);
            }
        }
    }

    public sealed class OciSourceService
    {
        public static readonly ActivitySource Telemetry = new("Estranged.Lfs.Oci");
        private readonly RepositoryDbContext db;

        public OciSourceService(RepositoryDbContext db) => this.db = db;

        public async Task<OciManifestResult> RegisterManifestAsync(
            Guid repositoryId,
            OciManifestRequest request,
            IObjectStreamReader blobs,
            CancellationToken token)
        {
            using var activity = Telemetry.StartActivity("oci.register_manifest", ActivityKind.Server);
            activity?.SetTag("lfs.repository.id", repositoryId.ToString("D"));
            activity?.SetTag("oci.commit_sha", request?.CommitSha);
            activity?.SetTag("oci.os", request?.Os);
            activity?.SetTag("appmana.sampling.reason", "network_trace");
            if (request == null) throw new ArgumentNullException(nameof(request));
            if (string.IsNullOrWhiteSpace(request.CommitSha) || request.CommitSha.Length > 64 ||
                request.CommitSha.Any(c => !char.IsLetterOrDigit(c) && c != '-' && c != '_'))
                throw new ArgumentException("Invalid commitSha.", nameof(request));

            var os = OciVirtualTar.NormalizeOs(request.Os);
            var entries = request.Entries ?? Array.Empty<OciSourceEntry>();
            if (entries.Length == 0) throw new ArgumentException("At least one entry is required.", nameof(request));

            var bucketCount = request.BucketCount <= 0 ? 16 : request.BucketCount;
            var grouped = new SortedDictionary<string, List<OciSourceEntry>>(StringComparer.Ordinal);
            foreach (var raw in entries)
            {
                var normPath = OciVirtualTar.NormalizeRelativePath(raw.Path);
                if (!raw.IsWhiteout) OciVirtualTar.ValidateOid(raw.Oid);
                var bucketKey = string.IsNullOrWhiteSpace(raw.BucketKey)
                    ? OciVirtualTar.AssignBucket(normPath, bucketCount)
                    : raw.BucketKey.Trim();
                if (!grouped.TryGetValue(bucketKey, out var list))
                {
                    list = new List<OciSourceEntry>();
                    grouped[bucketKey] = list;
                }
                list.Add(raw with { Path = normPath, BucketKey = bucketKey });
            }

            var descriptors = new List<OciLayerDescriptor>(grouped.Count);
            var diffIds = new List<string>(grouped.Count);
            var now = DateTime.UtcNow;

            foreach (var (bucketKey, bucketEntries) in grouped)
            {
                var canonicalJson = OciVirtualTar.CanonicalEntriesJson(bucketEntries);
                var entriesHash = OciVirtualTar.Sha256Prefixed($"{os}:{canonicalJson}");

                var existing = await db.OciLayers
                    .AsNoTracking()
                    .FirstOrDefaultAsync(x => x.RepositoryId == repositoryId && x.Os == os && x.EntriesHash == entriesHash, token)
                    .ConfigureAwait(false);

                if (existing != null)
                {
                    descriptors.Add(new OciLayerDescriptor(existing.MediaType, existing.Digest, existing.Size, existing.BucketKey, Reused: true));
                    diffIds.Add(existing.Digest);
                    continue;
                }

                var (digest, size) = await OciVirtualTar.ComputeLayerDigestAndSizeAsync(bucketEntries, os, blobs, token).ConfigureAwait(false);

                var byDigest = await db.OciLayers
                    .FindAsync(new object[] { repositoryId, digest }, token)
                    .ConfigureAwait(false);

                if (byDigest == null)
                {
                    db.OciLayers.Add(new OciSourceLayer
                    {
                        RepositoryId = repositoryId,
                        Digest = digest,
                        Os = os,
                        BucketKey = bucketKey,
                        EntriesHash = entriesHash,
                        Size = size,
                        MediaType = OciVirtualTar.LayerMediaType,
                        EntriesJson = canonicalJson,
                        CreatedAt = now,
                    });
                }

                descriptors.Add(new OciLayerDescriptor(OciVirtualTar.LayerMediaType, digest, size, bucketKey, Reused: false));
                diffIds.Add(digest);
            }

            var configObj = new
            {
                architecture = "amd64",
                os,
                rootfs = new { type = "layers", diff_ids = diffIds },
                config = new { },
            };
            var configJson = JsonSerializer.Serialize(configObj);
            var configBytes = Encoding.UTF8.GetBytes(configJson);
            var configDigest = OciVirtualTar.Sha256Prefixed(configBytes);

            var manifestObj = new
            {
                schemaVersion = 2,
                mediaType = OciVirtualTar.ManifestMediaType,
                config = new
                {
                    mediaType = OciVirtualTar.ConfigMediaType,
                    digest = configDigest,
                    size = configBytes.LongLength,
                },
                layers = descriptors.Select(d => new
                {
                    mediaType = d.MediaType,
                    digest = d.Digest,
                    size = d.Size,
                }).ToArray(),
            };
            var manifestJson = JsonSerializer.Serialize(manifestObj);
            var manifestDigest = OciVirtualTar.Sha256Prefixed(manifestJson);
            var tag = $"{request.CommitSha}-{os}";

            var existingManifest = await db.OciManifests
                .FindAsync(new object[] { repositoryId, tag }, token)
                .ConfigureAwait(false);

            if (existingManifest == null)
            {
                db.OciManifests.Add(new OciSourceManifest
                {
                    RepositoryId = repositoryId,
                    Tag = tag,
                    CommitSha = request.CommitSha,
                    Os = os,
                    Digest = manifestDigest,
                    ConfigDigest = configDigest,
                    ConfigJson = configJson,
                    ManifestJson = manifestJson,
                    CreatedAt = now,
                });
            }
            else
            {
                existingManifest.CommitSha = request.CommitSha;
                existingManifest.Os = os;
                existingManifest.Digest = manifestDigest;
                existingManifest.ConfigDigest = configDigest;
                existingManifest.ConfigJson = configJson;
                existingManifest.ManifestJson = manifestJson;
                existingManifest.CreatedAt = now;
            }

            await db.SaveChangesAsync(token).ConfigureAwait(false);
            var reusedCount = descriptors.Count(d => d.Reused);
            var totalBytes = descriptors.Sum(d => d.Size);
            var hashedBytes = descriptors.Where(d => !d.Reused).Sum(d => d.Size);
            activity?.SetTag("oci.manifest.tag", tag);
            activity?.SetTag("oci.manifest.digest", manifestDigest);
            activity?.SetTag("oci.layers.total", descriptors.Count);
            activity?.SetTag("oci.layers.reused", reusedCount);
            activity?.SetTag("oci.layers.hashed", descriptors.Count - reusedCount);
            activity?.SetTag("oci.layers.total_bytes", totalBytes);
            activity?.SetTag("oci.layers.hashed_bytes", hashedBytes);
            return new OciManifestResult(tag, manifestDigest, configDigest, descriptors.ToArray());
        }

        public Task<OciSourceManifest> GetManifestAsync(Guid repositoryId, string reference, CancellationToken token)
        {
            if (string.IsNullOrWhiteSpace(reference)) return Task.FromResult<OciSourceManifest>(null);
            if (reference.StartsWith("sha256:", StringComparison.Ordinal))
            {
                return db.OciManifests.AsNoTracking()
                    .FirstOrDefaultAsync(x => x.RepositoryId == repositoryId && x.Digest == reference, token);
            }
            return db.OciManifests.AsNoTracking()
                .SingleOrDefaultAsync(x => x.RepositoryId == repositoryId && x.Tag == reference, token);
        }

        public Task<OciSourceLayer> GetLayerAsync(Guid repositoryId, string digest, CancellationToken token) =>
            db.OciLayers.AsNoTracking()
                .SingleOrDefaultAsync(x => x.RepositoryId == repositoryId && x.Digest == digest, token);

        public Task<string> GetConfigJsonAsync(Guid repositoryId, string configDigest, CancellationToken token) =>
            db.OciManifests.AsNoTracking()
                .Where(x => x.RepositoryId == repositoryId && x.ConfigDigest == configDigest)
                .Select(x => x.ConfigJson)
                .FirstOrDefaultAsync(token);
    }
}
