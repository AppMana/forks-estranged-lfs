using System.Diagnostics;
using System.Formats.Tar;
using System.Security.Cryptography;
using System.Text;
using Estranged.Lfs.Data;
using Estranged.Lfs.Registry;
using Xunit;

namespace Estranged.Lfs.Registry.Tests;

public sealed class OciAlignedLayerTests
{
    private sealed class Blobs : IObjectStreamReader
    {
        public readonly Dictionary<string, byte[]> Content = new(StringComparer.Ordinal);
        public Task<Stream> OpenReadAsync(string oid, CancellationToken token) => Task.FromResult<Stream>(new MemoryStream(Content[oid], writable: false));
    }

    private static (OciSourceEntry[] Entries, Blobs Blobs, Dictionary<string, byte[]> Files) Fixture()
    {
        var blobs = new Blobs();
        var files = new Dictionary<string, byte[]>(StringComparer.Ordinal)
        {
            ["Assets/Art/big.tif"] = Enumerable.Range(0, 3 * 4096 + 123).Select(i => (byte)(i % 251)).ToArray(),
            ["Assets/Art/exact.bin"] = Enumerable.Repeat((byte)7, 8192).ToArray(),
            ["Assets/a.cs"] = Encoding.UTF8.GetBytes("class A {}\n"),
            ["Assets/" + new string('n', 120) + "/long-named-texture.png"] = Enumerable.Repeat((byte)3, 5000).ToArray(),
            ["Assets/Ünïcode/ファイル.bin"] = Enumerable.Repeat((byte)9, 4096).ToArray(),
            ["empty.txt"] = Array.Empty<byte>(),
        };
        var entries = files.Select(f =>
        {
            var oid = Convert.ToHexString(SHA256.HashData(f.Value)).ToLowerInvariant();
            blobs.Content[oid] = f.Value;
            return new OciSourceEntry(f.Key, oid, f.Value.Length, f.Key.EndsWith(".cs") ? "0755" : "0644");
        }).Append(new OciSourceEntry("Assets/Old/" + OciSourceTree.OpaqueMarker, null, 0, IsWhiteout: true))
          .Append(new OciSourceEntry("Assets/gone.png", null, 0, IsWhiteout: true)).ToArray();
        return (entries, blobs, files);
    }

    private static async Task<byte[]> Layer(OciSourceEntry[] entries, Blobs blobs, OciTarFormat format = OciTarFormat.Aligned)
    {
        await using var output = new MemoryStream();
        await OciVirtualTar.WriteLayerAsync(entries, "linux", blobs, output, default, format);
        return output.ToArray();
    }

    // Walks the raw tar: entry name (from PAX path when present), data offset and size.
    private static List<(string Name, char Type, long Offset, long Size)> Scan(byte[] tar)
    {
        var result = new List<(string, char, long, long)>();
        long pos = 0;
        string paxPath = null;
        long? paxSize = null;
        while (pos + 512 <= tar.Length && tar.Skip((int)pos).Take(512).Any(b => b != 0))
        {
            var header = tar.AsSpan((int)pos, 512);
            var type = (char)header[156];
            var size = Convert.ToInt64(Encoding.ASCII.GetString(header.Slice(124, 12)).Trim('\0', ' '), 8);
            var name = Encoding.ASCII.GetString(header.Slice(0, 100)).TrimEnd('\0');
            pos += 512;
            if (type == 'x')
            {
                var records = Encoding.UTF8.GetString(tar, (int)pos, (int)size);
                foreach (var record in records.Split('\n', StringSplitOptions.RemoveEmptyEntries))
                {
                    var kv = record[(record.IndexOf(' ') + 1)..];
                    var key = kv[..kv.IndexOf('=')];
                    if (key == "path") paxPath = kv[(kv.IndexOf('=') + 1)..];
                    if (key == "size") paxSize = long.Parse(kv[(kv.IndexOf('=') + 1)..]);
                }
                pos += (size + 511) / 512 * 512;
                continue;
            }
            size = paxSize ?? size;
            result.Add((paxPath ?? name, type, pos, size));
            paxPath = null; paxSize = null;
            pos += (size + 511) / 512 * 512;
        }
        return result;
    }

    [Fact]
    public async Task FileDataOfAtLeastOneBlockStartsOnA4096ByteBoundary()
    {
        var (entries, blobs, files) = Fixture();
        var scanned = Scan(await Layer(entries, blobs));
        foreach (var (path, data) in files)
        {
            var e = scanned.Single(s => s.Name == path);
            Assert.Equal(data.Length, e.Size);
            if (data.Length >= 4096) Assert.True(e.Offset % 4096 == 0, $"{path} data at {e.Offset}");
        }
        Assert.Contains(scanned, s => s.Name == "Assets/Old/.wh..wh..opq");
        Assert.Contains(scanned, s => s.Name == "Assets/.wh.gone.png");
    }

    [Fact]
    public async Task SmallFilesAreNotPadded()
    {
        var blobs = new Blobs();
        var entries = Enumerable.Range(0, 50).Select(i =>
        {
            var data = Encoding.UTF8.GetBytes($"guid: {i}\n");
            var oid = Convert.ToHexString(SHA256.HashData(data)).ToLowerInvariant();
            blobs.Content[oid] = data;
            return new OciSourceEntry($"Assets/f{i}.meta", oid, data.Length);
        }).ToArray();
        // One directory and 50 files, each a header and one data block, and the end of archive.
        Assert.Equal((1 + 50 * 2) * 512 + 1024, (await Layer(entries, blobs)).Length);
    }

    [Fact]
    public async Task TheSameEntriesGiveTheSameBytes()
    {
        var (entries, blobs, _) = Fixture();
        var first = await Layer(entries, blobs);
        var second = await Layer(entries.Reverse().ToArray(), blobs);
        Assert.Equal(first, second);
        var (digest, size) = await OciVirtualTar.ComputeLayerDigestAndSizeAsync(entries, "linux", blobs, default, OciTarFormat.Aligned);
        Assert.Equal(OciVirtualTar.Sha256Prefixed(first), digest);
        Assert.Equal(first.Length, size);
    }

    [Fact]
    public async Task ContentTimestampsSurviveRebakesAndIdentifyChangedBytes()
    {
        var (entries, blobs, _) = Fixture();
        var format = OciTarFormat.AlignedContentTime;
        var layer = await Layer(entries, blobs, format);
        Assert.Equal(layer, await Layer(entries.Reverse().ToArray(), blobs, format));
        Assert.All(Scan(layer).Where(x => x.Size >= 4096), x => Assert.Equal(0L, x.Offset % 4096));
        var a = entries.First(e => e.Path == "Assets/a.cs");
        var other = entries.First(e => e.Path == "Assets/Art/exact.bin");
        var changed = a with { Oid = other.Oid, Size = other.Size };
        async Task<DateTimeOffset> Timestamp(OciSourceEntry file)
        {
            await using var reader = new TarReader(new MemoryStream(await Layer(new[] { file }, blobs, format)));
            while (await reader.GetNextEntryAsync() is { } entry)
                if (entry.Name == file.Path) return entry.ModificationTime;
            throw new InvalidDataException(file.Path);
        }
        var originalTime = await Timestamp(a);
        Assert.NotEqual(DateTimeOffset.UnixEpoch, originalTime);
        Assert.NotEqual(originalTime, await Timestamp(changed));
        Assert.Equal(originalTime, await Timestamp(a with { Path = "moved.cs" }));
    }

    [Fact]
    public async Task TheLegacyFormatIsUnchanged()
    {
        var (entries, blobs, _) = Fixture();
        await using var legacy = new MemoryStream();
        await OciVirtualTar.WriteLayerAsync(entries, "linux", blobs, legacy, default);
        await using var explicitLegacy = new MemoryStream();
        await OciVirtualTar.WriteLayerAsync(entries, "linux", blobs, explicitLegacy, default, OciTarFormat.Legacy);
        Assert.Equal(legacy.ToArray(), explicitLegacy.ToArray());
    }

    [Fact]
    public async Task DotNetTarReaderReadsEveryFile()
    {
        var (entries, blobs, files) = Fixture();
        await using var reader = new TarReader(new MemoryStream(await Layer(entries, blobs)));
        var seen = new Dictionary<string, byte[]>(StringComparer.Ordinal);
        while (await reader.GetNextEntryAsync() is { } e)
        {
            if (e.EntryType != TarEntryType.RegularFile) continue;
            using var data = new MemoryStream();
            if (e.DataStream != null) await e.DataStream.CopyToAsync(data);
            seen[e.Name] = data.ToArray();
            Assert.Equal(DateTimeOffset.UnixEpoch, e.ModificationTime);
            Assert.Equal(0, e.Uid);
        }
        foreach (var (path, data) in files) Assert.Equal(data, seen[path]);
        Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute | UnixFileMode.GroupRead | UnixFileMode.GroupExecute | UnixFileMode.OtherRead | UnixFileMode.OtherExecute,
            (await ModeOf(await Layer(entries, blobs), "Assets/a.cs")));
    }

    private static async Task<UnixFileMode> ModeOf(byte[] tar, string name)
    {
        await using var reader = new TarReader(new MemoryStream(tar));
        while (await reader.GetNextEntryAsync() is { } e) if (e.Name == name) return e.Mode;
        throw new KeyNotFoundException(name);
    }

    [Theory]
    [InlineData("tar")]
    [InlineData("python3")]
    public async Task StockReadersExtractEveryFile(string tool)
    {
        var (entries, blobs, files) = Fixture();
        var dir = Directory.CreateTempSubdirectory("aligned-tar-");
        try
        {
            var tarPath = Path.Combine(dir.FullName, "layer.tar");
            await File.WriteAllBytesAsync(tarPath, await Layer(entries, blobs));
            var root = Directory.CreateDirectory(Path.Combine(dir.FullName, "root")).FullName;
            var start = tool == "tar"
                ? new ProcessStartInfo("tar", new[] { "-xf", tarPath, "-C", root })
                : new ProcessStartInfo("python3", new[] { "-I", "-c", "import sys, tarfile; tarfile.open(sys.argv[1]).extractall(sys.argv[2], filter='tar')", tarPath, root });
            start.RedirectStandardError = true;
            Process process;
            try { process = Process.Start(start); }
            catch (System.ComponentModel.Win32Exception) { return; }
            var stderr = await process.StandardError.ReadToEndAsync();
            await process.WaitForExitAsync();
            Assert.True(process.ExitCode == 0, stderr);
            foreach (var (path, data) in files) Assert.Equal(data, await File.ReadAllBytesAsync(Path.Combine(root, path)));
        }
        finally { dir.Delete(true); }
    }
}
