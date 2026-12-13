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
        public OciTarFormat TarFormat { get; set; }
        public DateTime CreatedAt { get; set; }
    }

    public sealed class OciManifestConflictException : Exception
    {
        public OciManifestConflictException(string tag) : base($"A different source tree is already registered for {tag}.") { }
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

    /// <summary>
    /// A commit's full tree. Kind says what the tree holds: <see cref="OciSourceKinds.Source"/> for every file of
    /// the commit, tagged &lt;commit&gt;-&lt;os&gt;, or <see cref="OciSourceKinds.Lfs"/> for its Git LFS files
    /// only, tagged &lt;commit&gt;-&lt;os&gt;-lfs. ParentCommit is the commit's first parent: a Linux source
    /// manifest of a commit whose parent has one is the parent's layers plus one layer of the changes.
    /// </summary>
    public sealed record OciManifestRequest(
        string CommitSha,
        string Os,
        OciSourceEntry[] Entries,
        int BucketCount = 16,
        string ParentCommit = null,
        string Kind = null,
        bool ContentTimestamps = false);

    public static class OciSourceKinds
    {
        public const string Source = "source";
        public const string Lfs = "lfs";
    }

    /// <summary>Image config labels that record how a source manifest was built.</summary>
    public static class OciSourceLabels
    {
        /// <summary>Layers of the baked base at the bottom of the manifest.</summary>
        public const string BaseLayers = "org.estranged.lfs.source.base-layers";
        /// <summary>Delta layers on top of the base; 0 for a baked manifest.</summary>
        public const string DeltaDepth = "org.estranged.lfs.source.delta-depth";
        /// <summary>File bytes of the baked base.</summary>
        public const string BaseBytes = "org.estranged.lfs.source.base-bytes";
        /// <summary>File bytes of all delta layers together.</summary>
        public const string DeltaBytes = "org.estranged.lfs.source.delta-bytes";
    }

    /// <summary>
    /// When a delta chain is baked again: past MaxDeltaDepth delta layers, or when the delta layers' file bytes
    /// exceed MaxDeltaFraction of the base's, since superseded and deleted files stay in the layers below.
    /// </summary>
    /// <param name="TarFormat">The format new layers are written in. Registered layers keep theirs.</param>
    public sealed record OciSourcePolicy(int MaxDeltaDepth = 32, double MaxDeltaFraction = 0.5, OciTarFormat TarFormat = OciTarFormat.Legacy);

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

    /// <summary>
    /// How a layer's tar is laid out. Legacy is the System.Formats.Tar PAX layout every existing layer digest was
    /// computed from. Aligned starts the data of each regular file of at least 4096 bytes on a 4096-byte boundary
    /// of the tar, padding its PAX header with a comment record, so a node can clone the file's blocks from the
    /// content store blob instead of writing a second copy.
    /// </summary>
    public enum OciTarFormat
    {
        Legacy = 0,
        Aligned = 1,
        AlignedContentTime = 2,
    }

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
            CancellationToken token,
            OciTarFormat format = OciTarFormat.Legacy)
        {
            using var reads = new StorageReads(Activity.Current);
            var normalizedOs = NormalizeOs(os);
            var ordered = entries
                .OrderBy(e => e.Path, StringComparer.Ordinal)
                .ThenBy(e => e.IsWhiteout)
                .ToArray();
            if (format is OciTarFormat.Aligned or OciTarFormat.AlignedContentTime)
            {
                await AlignedTar.WriteAsync(ordered, normalizedOs, blobs, output, reads, format == OciTarFormat.AlignedContentTime, token).ConfigureAwait(false);
                return;
            }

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
                    tarEntry.DataStream = new DeclaredLengthStream(blobStream, entry.Size, relPath, reads);
                    await writer.WriteEntryAsync(tarEntry, token).ConfigureAwait(false);
                }
            }
        }

        public static async Task<(string Digest, long Size)> ComputeLayerDigestAndSizeAsync(
            IReadOnlyList<OciSourceEntry> entries,
            string os,
            IObjectStreamReader blobs,
            CancellationToken token,
            OciTarFormat format = OciTarFormat.Legacy)
        {
            await using var sink = new HashingNullStream();
            await WriteLayerAsync(entries, os, blobs, sink, token, format).ConfigureAwait(false);
            return (sink.GetSha256Digest(), sink.BytesWritten);
        }

        /// <summary>
        /// Writes the Aligned format: ustar headers, a PAX header only where a path, a size or the alignment
        /// needs one, mtime 0, owner 0:0, directories 0755, then two zero blocks.
        /// </summary>
        private static class AlignedTar
        {
            private const int Block = 512;
            private const int Alignment = 4096;

            public static async Task WriteAsync(OciSourceEntry[] ordered, string os, IObjectStreamReader blobs, Stream output, StorageReads reads, bool contentTime, CancellationToken token)
            {
                long position = 0;
                async Task Write(byte[] bytes)
                {
                    await output.WriteAsync(bytes, token).ConfigureAwait(false);
                    position += bytes.Length;
                }

                var emittedDirs = new HashSet<string>(StringComparer.Ordinal);
                foreach (var entry in ordered)
                {
                    var relPath = NormalizeRelativePath(entry.Path);
                    var tarName = FormatTarEntryPath(relPath, os, entry.IsWhiteout);
                    for (var slash = tarName.IndexOf('/'); slash > 0; slash = tarName.IndexOf('/', slash + 1))
                    {
                        var dirName = tarName[..(slash + 1)];
                        if (emittedDirs.Add(dirName))
                            foreach (var block in Headers(dirName, '5', "0755", 0, position, align: false)) await Write(block);
                    }
                    var size = entry.IsWhiteout ? 0 : entry.Size;
                    var mode = entry.IsWhiteout ? "0644" : string.IsNullOrWhiteSpace(entry.Mode) ? "0644" : entry.Mode.Trim();
                    if (!entry.IsWhiteout) ValidateOid(entry.Oid);
                    var timestamp = contentTime && !entry.IsWhiteout ? entry.Oid : null;
                    foreach (var block in Headers(tarName, '0', mode, size, position, align: size >= Alignment, contentOid: timestamp)) await Write(block);
                    if (entry.IsWhiteout) continue;
                    await using (var blob = await blobs.OpenReadAsync(entry.Oid, token).ConfigureAwait(false))
                    await using (var data = new DeclaredLengthStream(blob, entry.Size, relPath, reads))
                    {
                        await data.CopyToAsync(output, 81920, token).ConfigureAwait(false);
                    }
                    position += size;
                    var pad = (Block - (int)(size % Block)) % Block;
                    if (pad > 0) await Write(new byte[pad]);
                }
                await Write(new byte[2 * Block]);
            }

            private static IEnumerable<byte[]> Headers(string name, char type, string mode, long size, long position, bool align, string contentOid = null)
            {
                var records = new List<(string Key, string Value)>();
                long seconds = 0;
                if (contentOid != null)
                {
                    // Keep unchanged files stable across commits and rebakes. Unity compares file times on import.
                    seconds = 315532800L + (Convert.ToUInt32(contentOid[..8], 16) & 0x3fffffff);
                    var nanos = Convert.ToUInt32(contentOid[8..16], 16) % 1000000000;
                    records.Add(("mtime", FormattableString.Invariant($"{seconds}.{nanos:D9}")));
                }
                var nameBytes = Encoding.UTF8.GetBytes(name);
                var ustarName = nameBytes.Length <= 100 && nameBytes.All(b => b < 0x80);
                if (!ustarName) records.Add(("path", name));
                var ustarSize = size <= 0x1FFFFFFFF; // 11 octal digits
                if (!ustarSize) records.Add(("size", size.ToString(CultureInfo.InvariantCulture)));

                byte[] pax = null;
                if (records.Count > 0 || align)
                {
                    var text = string.Concat(records.Select(r => Record(r.Key, r.Value)));
                    var length = Encoding.UTF8.GetByteCount(text);
                    if (align)
                    {
                        // The file's data follows the PAX header block, its data blocks and the file's header block.
                        var minimum = length + Record("comment", "").Length;
                        var blocks = (minimum + Block - 1) / Block;
                        while ((position + Block + (long)blocks * Block + Block) % Alignment != 0) blocks++;
                        text += Padding(blocks * Block - length);
                        length = blocks * Block;
                    }
                    pax = Encoding.UTF8.GetBytes(text);
                    yield return Ustar("././@PaxHeader", 'x', "0644", length);
                    var padded = new byte[(pax.Length + Block - 1) / Block * Block];
                    pax.CopyTo(padded, 0);
                    for (var i = 0; i < padded.Length; i += Block) yield return padded.AsSpan(i, Block).ToArray();
                }
                yield return Ustar(ustarName ? name : Ascii(name), type, mode, ustarSize ? size : 0, seconds);
            }

            private static string Ascii(string name)
            {
                var ascii = new string(name.Select(c => c < 0x80 ? c : '_').ToArray());
                return ascii.Length <= 100 ? ascii : ascii[^100..];
            }

            private static string Record(string key, string value)
            {
                var body = $" {key}={value}\n";
                var bodyLength = Encoding.UTF8.GetByteCount(body);
                var length = bodyLength + 1;
                while (length.ToString(CultureInfo.InvariantCulture).Length + bodyLength != length) length++;
                return length.ToString(CultureInfo.InvariantCulture) + body;
            }

            // A comment record of exactly length bytes.
            private static string Padding(int length)
            {
                var empty = Record("comment", "").Length;
                for (var value = length - empty; value >= 0; value--)
                {
                    var record = Record("comment", new string('0', value));
                    if (record.Length == length) return record;
                }
                throw new InvalidOperationException($"No comment record is {length} bytes long.");
            }

            private static byte[] Ustar(string name, char type, string mode, long size, long seconds = 0)
            {
                var h = new byte[Block];
                Encoding.ASCII.GetBytes(name).AsSpan(0, Math.Min(100, name.Length)).CopyTo(h);
                void Octal(int offset, int width, long value) =>
                    Encoding.ASCII.GetBytes(Convert.ToString(value, 8).PadLeft(width - 1, '0') + "\0").CopyTo(h, offset);
                Octal(100, 8, Convert.ToInt64(mode, 8) & 0x1FF);
                Octal(108, 8, 0);
                Octal(116, 8, 0);
                Octal(124, 12, size);
                Octal(136, 12, seconds);
                h[156] = (byte)type;
                Encoding.ASCII.GetBytes("ustar\0" + "00").CopyTo(h, 257);
                Octal(329, 8, 0);
                Octal(337, 8, 0);
                for (var i = 148; i < 156; i++) h[i] = (byte)' ';
                var sum = h.Sum(b => (long)b);
                Encoding.ASCII.GetBytes(Convert.ToString(sum, 8).PadLeft(6, '0') + "\0 ").CopyTo(h, 148);
                return h;
            }
        }

        /// <summary>
        /// Presents a forward-only blob as a stream of its manifest size, so the tar header is written before
        /// the data without buffering, and fails when storage holds a different number of bytes.
        /// </summary>
        private sealed class StorageReads(Activity activity) : IDisposable
        {
            public long Opens;
            public long Bytes;
            public void Dispose()
            {
                if (activity?.IsAllDataRequested != true) return;
                // A registration can hash several layers on the same span.
                activity.SetTag("oci.storage.objects_opened", (activity.GetTagItem("oci.storage.objects_opened") as long? ?? 0) + Opens);
                activity.SetTag("oci.storage.object_bytes_read", (activity.GetTagItem("oci.storage.object_bytes_read") as long? ?? 0) + Bytes);
            }
        }

        private sealed class DeclaredLengthStream : Stream
        {
            private readonly Stream inner;
            private readonly long length;
            private readonly string path;
            private long position;

            private readonly StorageReads reads;

            public DeclaredLengthStream(Stream inner, long length, string path, StorageReads reads)
            {
                if (length < 0) throw new InvalidDataException($"Entry '{path}' declares a negative size.");
                this.inner = inner;
                this.length = length;
                this.path = path;
                this.reads = reads;
                reads.Opens++;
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
                reads.Bytes += read;
                position += read;
                if (position == length && await inner.ReadAsync(new byte[1], cancellationToken).ConfigureAwait(false) != 0)
                {
                    reads.Bytes++;
                    throw Mismatch("more");
                }
                return read;
            }

            private int Advance(int read)
            {
                if (read == 0) throw Mismatch("fewer");
                reads.Bytes += read;
                position += read;
                if (position == length) RequireEnd();
                return read;
            }

            private void RequireEnd()
            {
                if (inner.Read(new byte[1]) != 0)
                {
                    reads.Bytes++;
                    throw Mismatch("more");
                }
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

    /// <summary>
    /// A commit's tree as path to file entry, and the overlay layer that turns one tree into another: the files
    /// added or modified, a whiteout for each deleted path whose directory survives (one for a deleted directory),
    /// and an opaque marker for a surviving directory that keeps none of its files and loses some.
    /// </summary>
    public static class OciSourceTree
    {
        /// <summary>Entry name of an opaque directory marker; the tar holds it as .wh..wh..opq.</summary>
        public const string OpaqueMarker = ".wh..opq";
        public const string DeltaBucket = "delta";

        public static void ValidateRequestEntry(OciSourceEntry entry)
        {
            if (entry.IsWhiteout) throw new ArgumentException($"Entries are files; the registry writes whiteouts: {entry.Path}", nameof(entry));
            var path = OciVirtualTar.NormalizeRelativePath(entry.Path);
            if (path.Split('/').Any(s => s.StartsWith(".wh.", StringComparison.Ordinal)))
                throw new ArgumentException($"Overlay reads files named .wh.* as whiteouts: {entry.Path}", nameof(entry));
            OciVirtualTar.ValidateOid(entry.Oid);
        }

        /// <summary>Rejects a tree that lists a path twice or uses a file's path as a directory.</summary>
        public static void ValidateTree(IReadOnlyCollection<OciSourceEntry> entries)
        {
            var files = new HashSet<string>(StringComparer.Ordinal);
            foreach (var e in entries)
                if (!files.Add(e.Path)) throw new ArgumentException($"Entry path is listed twice: {e.Path}", nameof(entries));
            foreach (var e in entries)
                foreach (var ancestor in Ancestors(e.Path))
                    if (files.Contains(ancestor)) throw new ArgumentException($"Entry path is both a file and a directory: {ancestor}", nameof(entries));
        }

        public static Dictionary<string, OciSourceEntry> Build(IEnumerable<IEnumerable<OciSourceEntry>> layers)
        {
            var tree = new Dictionary<string, OciSourceEntry>(StringComparer.Ordinal);
            foreach (var layer in layers) Apply(tree, layer);
            return tree;
        }

        public static bool SameTree(IReadOnlyDictionary<string, OciSourceEntry> tree, IReadOnlyCollection<OciSourceEntry> entries) =>
            tree.Count == entries.Count && entries.All(e => tree.TryGetValue(e.Path, out var t) && SameFile(t, e));

        public static bool SameFile(OciSourceEntry a, OciSourceEntry b) =>
            a.Oid == b.Oid && a.Size == b.Size && Mode(a) == Mode(b);

        private static string Mode(OciSourceEntry e) => string.IsNullOrWhiteSpace(e.Mode) ? "0644" : e.Mode.Trim();

        private static IEnumerable<string> Ancestors(string path)
        {
            for (var i = path.IndexOf('/'); i > 0; i = path.IndexOf('/', i + 1)) yield return path[..i];
        }

        private static bool Under(string path, string directory) =>
            path.Length > directory.Length && path[directory.Length] == '/' && path.StartsWith(directory, StringComparison.Ordinal);

        /// <summary>Applies one layer's entries to a tree, as overlay stacks the layer on the ones below.</summary>
        public static void Apply(Dictionary<string, OciSourceEntry> tree, IEnumerable<OciSourceEntry> layer)
        {
            var entries = layer.ToArray();
            foreach (var e in entries.Where(e => e.IsWhiteout))
            {
                var opaque = e.Path == OpaqueMarker || e.Path.EndsWith("/" + OpaqueMarker, StringComparison.Ordinal);
                var target = opaque ? (e.Path == OpaqueMarker ? "" : e.Path[..^(OpaqueMarker.Length + 1)]) : e.Path;
                foreach (var path in tree.Keys.Where(p => (!opaque && p == target) || (target.Length == 0 ? opaque : Under(p, target))).ToArray())
                    tree.Remove(path);
            }
            // Directories of the tree so far; a stale extra entry costs only a scan that finds nothing.
            var directories = new HashSet<string>(tree.Keys.SelectMany(Ancestors), StringComparer.Ordinal);
            foreach (var e in entries.Where(e => !e.IsWhiteout))
            {
                foreach (var ancestor in Ancestors(e.Path))
                {
                    tree.Remove(ancestor);
                    directories.Add(ancestor);
                }
                if (directories.Remove(e.Path))
                    foreach (var path in tree.Keys.Where(p => Under(p, e.Path)).ToArray()) tree.Remove(path);
                tree[e.Path] = e;
            }
        }

        /// <summary>The layer that turns the parent's tree into the child's.</summary>
        public static List<OciSourceEntry> Delta(IReadOnlyDictionary<string, OciSourceEntry> parent, IReadOnlyCollection<OciSourceEntry> child)
        {
            var childFiles = child.ToDictionary(e => e.Path, StringComparer.Ordinal);
            var childDirs = new HashSet<string>(child.SelectMany(e => Ancestors(e.Path)), StringComparer.Ordinal);
            var unchanged = new HashSet<string>(child.Where(c => parent.TryGetValue(c.Path, out var p) && SameFile(p, c)).Select(c => c.Path), StringComparer.Ordinal);
            var deleted = parent.Keys.Where(p => !childFiles.ContainsKey(p)).OrderBy(p => p, StringComparer.Ordinal).ToArray();

            // A surviving directory that keeps none of its files and loses some is replaced: one opaque marker
            // hides everything below it, and the child's files under it are all in the layer already.
            var keepsFile = new HashSet<string>(StringComparer.Ordinal);
            var losesFile = new HashSet<string>(StringComparer.Ordinal);
            foreach (var path in parent.Keys)
            {
                var kept = unchanged.Contains(path);
                var lost = !childFiles.ContainsKey(path);
                foreach (var ancestor in Ancestors(path))
                {
                    if (kept) keepsFile.Add(ancestor);
                    if (lost) losesFile.Add(ancestor);
                }
            }
            var opaque = new List<string>();
            foreach (var directory in losesFile.Where(d => childDirs.Contains(d) && !keepsFile.Contains(d))
                         .OrderBy(d => d.Count(c => c == '/')).ThenBy(d => d, StringComparer.Ordinal))
            {
                if (opaque.Any(o => Under(directory, o))) continue;
                opaque.Add(directory);
            }

            var whiteouts = new SortedSet<string>(StringComparer.Ordinal);
            foreach (var path in deleted)
            {
                if (opaque.Any(o => Under(path, o))) continue;
                foreach (var prefix in Ancestors(path).Append(path))
                {
                    // A file in the child at this path hides the parent's directory below it.
                    if (childFiles.ContainsKey(prefix)) break;
                    if (childDirs.Contains(prefix)) continue;
                    whiteouts.Add(prefix);
                    break;
                }
            }

            return child.Where(c => !unchanged.Contains(c.Path))
                .Concat(whiteouts.Select(w => new OciSourceEntry(w, null, 0, IsWhiteout: true)))
                .Concat(opaque.Select(o => new OciSourceEntry($"{o}/{OpaqueMarker}", null, 0, IsWhiteout: true)))
                .OrderBy(e => e.Path, StringComparer.Ordinal)
                .ToList();
        }
    }

    public sealed class OciSourceService
    {
        public static readonly ActivitySource Telemetry = new("Estranged.Lfs.Oci");
        private readonly RepositoryDbContext db;
        private readonly OciSourcePolicy policy;

        public OciSourceService(RepositoryDbContext db, OciSourcePolicy policy = null)
        {
            this.db = db;
            this.policy = policy ?? new OciSourcePolicy();
        }

        private static void ValidateCommit(string commit, string name)
        {
            if (string.IsNullOrWhiteSpace(commit) || commit.Length > 64 ||
                commit.Any(c => !char.IsLetterOrDigit(c) && c != '-' && c != '_'))
                throw new ArgumentException($"Invalid {name}.", name);
        }

        private sealed record Chain(int BaseLayers, int DeltaDepth, long BaseBytes, long DeltaBytes);

        private static Chain ReadChain(string configJson, OciSourceLayer[] layers, IReadOnlyDictionary<string, OciSourceEntry> tree)
        {
            using var config = JsonDocument.Parse(configJson);
            string Label(string name) =>
                config.RootElement.TryGetProperty("config", out var c) && c.ValueKind == JsonValueKind.Object &&
                c.TryGetProperty("Labels", out var l) && l.ValueKind == JsonValueKind.Object &&
                l.TryGetProperty(name, out var v) ? v.GetString() : null;
            var depth = Label(OciSourceLabels.DeltaDepth);
            // A manifest registered before delta layers is a baked base of all its layers.
            if (depth == null) return new Chain(layers.Length, 0, tree.Values.Sum(e => e.Size), 0);
            return new Chain(
                int.Parse(Label(OciSourceLabels.BaseLayers), CultureInfo.InvariantCulture),
                int.Parse(depth, CultureInfo.InvariantCulture),
                long.Parse(Label(OciSourceLabels.BaseBytes), CultureInfo.InvariantCulture),
                long.Parse(Label(OciSourceLabels.DeltaBytes), CultureInfo.InvariantCulture));
        }

        /// <summary>The manifest's layer rows in manifest order, or null when one is missing.</summary>
        private async Task<OciSourceLayer[]> LoadLayersAsync(Guid repositoryId, OciSourceManifest manifest, CancellationToken token)
        {
            using var document = JsonDocument.Parse(manifest.ManifestJson);
            var digests = document.RootElement.GetProperty("layers").EnumerateArray().Select(l => l.GetProperty("digest").GetString()).ToArray();
            var rows = await db.OciLayers.AsNoTracking()
                .Where(x => x.RepositoryId == repositoryId && digests.Contains(x.Digest))
                .ToDictionaryAsync(x => x.Digest, token)
                .ConfigureAwait(false);
            return digests.All(rows.ContainsKey) ? digests.Select(d => rows[d]).ToArray() : null;
        }

        private static Dictionary<string, OciSourceEntry> TreeOf(IEnumerable<OciSourceLayer> layers) =>
            OciSourceTree.Build(layers.Select(l => OciVirtualTar.DeserializeEntries(l.EntriesJson)));

        private static OciLayerDescriptor Reuse(OciSourceLayer layer) =>
            new(layer.MediaType, layer.Digest, layer.Size, layer.BucketKey, Reused: true);

        private async Task<OciLayerDescriptor> LayerAsync(
            Guid repositoryId, string os, string bucketKey, IReadOnlyList<OciSourceEntry> entries, IObjectStreamReader blobs, DateTime now, OciTarFormat format, CancellationToken token)
        {
            var canonicalJson = OciVirtualTar.CanonicalEntriesJson(entries);
            // Legacy hashes keep their original form so existing layers are still found.
            var entriesHash = OciVirtualTar.Sha256Prefixed(format == OciTarFormat.Legacy
                ? $"{os}:{canonicalJson}"
                : $"{os}:{format.ToString().ToLowerInvariant()}:{canonicalJson}");

            var existing = await db.OciLayers
                .AsNoTracking()
                .FirstOrDefaultAsync(x => x.RepositoryId == repositoryId && x.Os == os && x.EntriesHash == entriesHash, token)
                .ConfigureAwait(false);
            if (existing != null) return Reuse(existing);

            var (digest, size) = await OciVirtualTar.ComputeLayerDigestAndSizeAsync(entries, os, blobs, token, format).ConfigureAwait(false);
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
                    TarFormat = format,
                    CreatedAt = now,
                });
            }
            return new OciLayerDescriptor(OciVirtualTar.LayerMediaType, digest, size, bucketKey, Reused: false);
        }

        public Task<OciManifestResult> RegisterManifestAsync(
            Guid repositoryId,
            OciManifestRequest request,
            IObjectStreamReader blobs,
            CancellationToken token) => RegisterManifestAsync(repositoryId, request, blobs, token, retried: false);

        private async Task<OciManifestResult> RegisterManifestAsync(
            Guid repositoryId,
            OciManifestRequest request,
            IObjectStreamReader blobs,
            CancellationToken token,
            bool retried)
        {
            using var activity = Telemetry.StartActivity("oci.register_manifest", ActivityKind.Server);
            activity?.SetTag("lfs.repository.id", repositoryId.ToString("D"));
            activity?.SetTag("oci.commit_sha", request?.CommitSha);
            activity?.SetTag("oci.parent_commit", request?.ParentCommit);
            activity?.SetTag("oci.os", request?.Os);
            activity?.SetTag("oci.kind", request?.Kind);
            activity?.SetTag("appmana.sampling.reason", "network_trace");
            if (request == null) throw new ArgumentNullException(nameof(request));
            ValidateCommit(request.CommitSha, "commitSha");
            if (request.ParentCommit != null) ValidateCommit(request.ParentCommit, "parentCommit");
            if (request.Kind != OciSourceKinds.Source && request.Kind != OciSourceKinds.Lfs)
                throw new ArgumentException($"Kind must be '{OciSourceKinds.Source}' or '{OciSourceKinds.Lfs}'.", nameof(request));

            var os = OciVirtualTar.NormalizeOs(request.Os);
            var entries = (request.Entries ?? Array.Empty<OciSourceEntry>()).Select(raw =>
            {
                OciSourceTree.ValidateRequestEntry(raw);
                return raw with { Path = OciVirtualTar.NormalizeRelativePath(raw.Path) };
            }).ToArray();
            var alignLfs = os == "linux" && request.Kind == OciSourceKinds.Lfs;
            if (request.ContentTimestamps && !alignLfs) throw new ArgumentException("Content timestamps require a Linux LFS image.");
            var format = request.ContentTimestamps ? OciTarFormat.AlignedContentTime : alignLfs ? OciTarFormat.Aligned : policy.TarFormat;
            var lfsSuffix = request.ContentTimestamps ? "lfs-v2" : "lfs";
            if (entries.Length == 0 && request.Kind != OciSourceKinds.Lfs) throw new ArgumentException("At least one entry is required.", nameof(request));
            OciSourceTree.ValidateTree(entries);

            var tag = request.Kind == OciSourceKinds.Lfs ? $"{request.CommitSha}-{os}-{lfsSuffix}" : $"{request.CommitSha}-{os}";
            activity?.SetTag("oci.manifest.tag", tag);
            var existingManifest = await db.OciManifests
                .FindAsync(new object[] { repositoryId, tag }, token)
                .ConfigureAwait(false);
            if (existingManifest != null)
            {
                // A commit's tree does not change, so its manifest is kept, and with it the layers builders hold.
                var existingLayers = await LoadLayersAsync(repositoryId, existingManifest, token).ConfigureAwait(false);
                if (existingLayers == null || !OciSourceTree.SameTree(TreeOf(existingLayers), entries))
                    throw new OciManifestConflictException(tag);
                activity?.SetTag("oci.manifest.digest", existingManifest.Digest);
                activity?.SetTag("oci.manifest.kept", true);
                activity?.SetTag("oci.layers.total", existingLayers.Length);
                activity?.SetTag("oci.layers.reused", existingLayers.Length);
                return new OciManifestResult(tag, existingManifest.Digest, existingManifest.ConfigDigest, existingLayers.Select(Reuse).ToArray());
            }

            var now = DateTime.UtcNow;
            var descriptors = new List<OciLayerDescriptor>();
            Chain chain = null;

            if (os == "linux" && request.ParentCommit != null)
            {
                var parentTag = request.Kind == OciSourceKinds.Lfs ? $"{request.ParentCommit}-{os}-{lfsSuffix}" : $"{request.ParentCommit}-{os}";
                var parent = await db.OciManifests.AsNoTracking()
                    .SingleOrDefaultAsync(x => x.RepositoryId == repositoryId && x.Tag == parentTag, token)
                    .ConfigureAwait(false);
                var parentLayers = parent == null ? null : await LoadLayersAsync(repositoryId, parent, token).ConfigureAwait(false);
                activity?.SetTag("oci.parent.found", parentLayers != null);
                if (parentLayers != null && (!alignLfs || parentLayers.All(l => l.TarFormat == format)))
                {
                    var parentTree = TreeOf(parentLayers);
                    var parentChain = ReadChain(parent.ConfigJson, parentLayers, parentTree);
                    var delta = OciSourceTree.Delta(parentTree, entries)
                        .Select(e => e with { BucketKey = OciSourceTree.DeltaBucket }).ToList();
                    var deltaBytes = delta.Where(e => !e.IsWhiteout).Sum(e => e.Size);
                    activity?.SetTag("oci.delta.entries", delta.Count);
                    activity?.SetTag("oci.delta.bytes", deltaBytes);
                    if (delta.Count == 0)
                    {
                        descriptors.AddRange(parentLayers.Select(Reuse));
                        chain = parentChain;
                    }
                    else if (parentChain.DeltaDepth + 1 <= policy.MaxDeltaDepth &&
                             parentChain.DeltaBytes + deltaBytes <= policy.MaxDeltaFraction * parentChain.BaseBytes)
                    {
                        descriptors.AddRange(parentLayers.Select(Reuse));
                        descriptors.Add(await LayerAsync(repositoryId, os, OciSourceTree.DeltaBucket, delta, blobs, now, format, token).ConfigureAwait(false));
                        chain = parentChain with { DeltaDepth = parentChain.DeltaDepth + 1, DeltaBytes = parentChain.DeltaBytes + deltaBytes };
                    }
                    else
                    {
                        activity?.SetTag("oci.rebaked", true);
                    }
                }
            }

            if (chain == null)
            {
                // Bake: the whole tree in path-disjoint buckets, so the same tree always gives the same layers.
                var bucketCount = request.BucketCount <= 0 ? 16 : request.BucketCount;
                var grouped = new SortedDictionary<string, List<OciSourceEntry>>(StringComparer.Ordinal);
                foreach (var entry in entries)
                {
                    var bucketKey = string.IsNullOrWhiteSpace(entry.BucketKey)
                        ? OciVirtualTar.AssignBucket(entry.Path, bucketCount)
                        : entry.BucketKey.Trim();
                    if (!grouped.TryGetValue(bucketKey, out var list))
                    {
                        list = new List<OciSourceEntry>();
                        grouped[bucketKey] = list;
                    }
                    list.Add(entry with { BucketKey = bucketKey });
                }
                foreach (var (bucketKey, bucketEntries) in grouped)
                    descriptors.Add(await LayerAsync(repositoryId, os, bucketKey, bucketEntries, blobs, now, format, token).ConfigureAwait(false));
                chain = new Chain(grouped.Count, 0, entries.Sum(e => e.Size), 0);
            }

            var labels = new SortedDictionary<string, string>(StringComparer.Ordinal)
            {
                [OciSourceLabels.BaseLayers] = chain.BaseLayers.ToString(CultureInfo.InvariantCulture),
                [OciSourceLabels.DeltaDepth] = chain.DeltaDepth.ToString(CultureInfo.InvariantCulture),
                [OciSourceLabels.BaseBytes] = chain.BaseBytes.ToString(CultureInfo.InvariantCulture),
                [OciSourceLabels.DeltaBytes] = chain.DeltaBytes.ToString(CultureInfo.InvariantCulture),
            };
            var document = ImageDocument(repositoryId, tag, request.CommitSha, os, descriptors, labels, now);
            db.OciManifests.Add(document);
            var manifestDigest = document.Digest;
            var configDigest = document.ConfigDigest;
            try
            {
                await db.SaveChangesAsync(token).ConfigureAwait(false);
            }
            catch (DbUpdateException e) when (!retried && e.InnerException is Npgsql.PostgresException { SqlState: Npgsql.PostgresErrorCodes.UniqueViolation })
            {
                // Another target registered the same commit, or a layer of it, first: registering
                // again finds its rows and keeps the manifest when the tree is the same.
                db.ChangeTracker.Clear();
                activity?.SetTag("oci.registration.raced", true);
                return await RegisterManifestAsync(repositoryId, request, blobs, token, retried: true).ConfigureAwait(false);
            }
            var reusedCount = descriptors.Count(d => d.Reused);
            var totalBytes = descriptors.Sum(d => d.Size);
            var hashedBytes = descriptors.Where(d => !d.Reused).Sum(d => d.Size);
            activity?.SetTag("oci.manifest.digest", manifestDigest);
            activity?.SetTag("oci.delta.depth", chain.DeltaDepth);
            activity?.SetTag("oci.layers.total", descriptors.Count);
            activity?.SetTag("oci.layers.reused", reusedCount);
            activity?.SetTag("oci.layers.hashed", descriptors.Count - reusedCount);
            activity?.SetTag("oci.layers.total_bytes", totalBytes);
            activity?.SetTag("oci.layers.hashed_bytes", hashedBytes);
            return new OciManifestResult(tag, manifestDigest, configDigest, descriptors.ToArray());
        }

        private static OciSourceManifest ImageDocument(Guid repositoryId, string tag, string commit, string os,
            IReadOnlyList<OciLayerDescriptor> descriptors, SortedDictionary<string, string> labels, DateTime now)
        {
            var configObj = new
            {
                architecture = "amd64",
                os,
                rootfs = new { type = "layers", diff_ids = descriptors.Select(d => d.Digest).ToList() },
                config = new
                {
                    Labels = labels
                },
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

            return new OciSourceManifest
            {
                RepositoryId = repositoryId,
                Tag = tag,
                CommitSha = commit,
                Os = os,
                Digest = manifestDigest,
                ConfigDigest = configDigest,
                ConfigJson = configJson,
                ManifestJson = manifestJson,
                CreatedAt = now,
            };
        }

        // containerd joins an overlay's data options and refuses more than one
        // page (core/mount/mount_linux.go). Past 3584 bytes it rewrites the
        // lowerdirs relative to the snapshots directory, so each lower costs its
        // snapshot ID (a bolt sequence, at most 20 digits), "/fs" and a ':'.
        // A writable view also carries absolute workdir= and upperdir= paths
        // under the snapshotter root (allowed 128 bytes; k0s uses 61), index=off
        // and userxattr, joined by commas.
        const int MountDataLimit = 4096;
        const int MaxSnapshotIdLength = 20;
        const int MaxSnapshotterRootLength = 128;
        static readonly int FixedMountDataLength =
            ("workdir=".Length + MaxSnapshotterRootLength + "/snapshots/".Length + MaxSnapshotIdLength + "/work".Length) +
            ("upperdir=".Length + MaxSnapshotterRootLength + "/snapshots/".Length + MaxSnapshotIdLength + "/fs".Length) +
            "index=off".Length + "userxattr".Length + "lowerdir=".Length + 4;
        public static readonly int MaxComposedLayers =
            (MountDataLimit - FixedMountDataLength + 1) / (MaxSnapshotIdLength + "/fs".Length + 1);

        public async Task<OciSourceManifest> ComposeLinuxAsync(Guid id, string commit,
            IReadOnlyList<OciLayerDescriptor> verifiedGitLayers, CancellationToken token, bool contentTimestamps = false)
        {
            ValidateCommit(commit, nameof(commit));
            var suffix = contentTimestamps ? "-v2" : "";
            var lfs = await GetManifestAsync(id, $"{commit}-linux-lfs{suffix}", token).ConfigureAwait(false);
            if (lfs == null) throw new ArgumentException("Register the commit's LFS tree first.");
            var virtualLayers = await LoadLayersAsync(id, lfs, token).ConfigureAwait(false);
            if (virtualLayers == null) throw new InvalidOperationException("Missing registered virtual layer.");
            var tag = $"{commit}-linux-composed{suffix}";
            var descriptors = virtualLayers.Select(Reuse).Concat(verifiedGitLayers).ToArray();
            if (descriptors.Length > MaxComposedLayers)
                throw new ArgumentException($"A composed image of {descriptors.Length} layers exceeds the {MaxComposedLayers} that fit containerd's overlay mount data; rebake the Git layers.");
            var document = ImageDocument(id, tag, commit, "linux", descriptors, new SortedDictionary<string, string>(), DateTime.UtcNow);
            var existing = await GetManifestAsync(id, tag, token).ConfigureAwait(false);
            if (existing != null)
            {
                if (existing.Digest != document.Digest) throw new OciManifestConflictException(tag);
                return existing;
            }
            db.OciManifests.Add(document);
            try
            {
                await db.SaveChangesAsync(token).ConfigureAwait(false);
            }
            catch (DbUpdateException e) when (e.InnerException is Npgsql.PostgresException { SqlState: Npgsql.PostgresErrorCodes.UniqueViolation })
            {
                db.Entry(document).State = EntityState.Detached;
                var winner = await GetManifestAsync(id, tag, token).ConfigureAwait(false);
                if (winner == null) throw;
                if (winner.Digest != document.Digest) throw new OciManifestConflictException(tag);
                return winner;
            }
            return document;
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
