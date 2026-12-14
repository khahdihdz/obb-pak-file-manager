using System.Buffers.Binary;
using System.IO.Compression;
using System.Text;
using Xunit;

namespace ObbPakManager.Core.Tests;

public class CoreTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "obbpak-tests-" + Guid.NewGuid().ToString("N"));

    public CoreTests() => Directory.CreateDirectory(_dir);
    public void Dispose() => Directory.Delete(_dir, recursive: true);

    private string WriteTemp(string name, byte[] data)
    {
        string path = Path.Combine(_dir, name);
        File.WriteAllBytes(path, data);
        return path;
    }

    [Fact]
    public void Crc32_KnownVector()
    {
        Assert.Equal(0xCBF43926u, Crc32.Compute(Encoding.ASCII.GetBytes("123456789")));
        Assert.Equal(0u, Crc32.Compute(ReadOnlySpan<byte>.Empty));
    }

    [Fact]
    public async Task Zip_RoundTrip_ReplaceDeleteAddRename()
    {
        string a = WriteTemp("a.txt", Encoding.UTF8.GetBytes("xin chào"));
        string b = WriteTemp("b.bin", new byte[] { 1, 2, 3, 4, 5 });
        string zipPath = Path.Combine(_dir, "test.zip");
        await using (var fs = File.Create(zipPath))
        {
            await ZipArchive.RebuildAsync(null, new[]
            {
                new ZipRebuildItem { Name = "dir/a.txt", ReplacementPath = a },
                new ZipRebuildItem { Name = "dir/b.bin", ReplacementPath = b },
                new ZipRebuildItem { Name = "old.txt", ReplacementPath = a },
            }, fs);
        }

        ZipInfo info;
        await using (var fs = File.OpenRead(zipPath))
            info = await ZipArchive.ReadAsync(fs);
        Assert.Equal(3, info.Entries.Count);
        Assert.All(info.Entries, e => Assert.Equal((ushort)0, e.Method));

        // Thay dir/a.txt, xoá dir/b.bin, đổi tên old.txt -> new.txt, thêm extra/c.txt
        string a2 = WriteTemp("a2.txt", Encoding.UTF8.GetBytes("nội dung mới dài hơn"));
        string zip2Path = Path.Combine(_dir, "test2.zip");
        await using (var src = File.OpenRead(zipPath))
        await using (var dst = File.Create(zip2Path))
        {
            var items = new List<ZipRebuildItem>
            {
                new() { Name = "dir/a.txt", Original = info.Entries[0], ReplacementPath = a2 },
                new() { Name = "new.txt", Original = info.Entries[2] },
                new() { Name = "extra/c.txt", ReplacementPath = b },
            };
            var (bytes, entries) = await ZipArchive.RebuildAsync(src, items, dst);
            Assert.Equal(3, entries);
            Assert.Equal(new FileInfo(zip2Path).Length, bytes);
        }

        await using var fs2 = File.OpenRead(zip2Path);
        var info2 = await ZipArchive.ReadAsync(fs2);
        Assert.Equal(new[] { "dir/a.txt", "new.txt", "extra/c.txt" },
            info2.Entries.Select(e => e.Name).ToArray());

        using var ms = new MemoryStream();
        await ZipArchive.ExtractAsync(fs2, info2.Entries[0], ms);
        Assert.Equal("nội dung mới dài hơn", Encoding.UTF8.GetString(ms.ToArray()));

        var (ok, _) = await ZipArchive.VerifyCrcAsync(fs2, info2.Entries[1]);
        Assert.True(ok);
    }

    [Fact]
    public async Task Zip_DeflateEntry_ExtractAndCrc()
    {
        string zipPath = Path.Combine(_dir, "deflate.zip");
        using (var archive = System.IO.Compression.ZipFile.Open(zipPath, ZipArchiveMode.Create))
        {
            var entry = archive.CreateEntry("hello.txt", CompressionLevel.Optimal);
            await using var writer = new StreamWriter(entry.Open());
            await writer.WriteAsync(string.Concat(Enumerable.Repeat("hello deflate ", 500)));
        }

        await using var fs = File.OpenRead(zipPath);
        var info = await ZipArchive.ReadAsync(fs);
        var e = Assert.Single(info.Entries);
        Assert.Equal((ushort)8, e.Method);
        using var ms = new MemoryStream();
        await ZipArchive.ExtractAsync(fs, e, ms);
        Assert.Equal(e.Size, ms.Length);
        var (ok, _) = await ZipArchive.VerifyCrcAsync(fs, e);
        Assert.True(ok);
        byte[] prefix = await ZipArchive.ReadPrefixAsync(fs, e, 14);
        Assert.Equal("hello deflate ", Encoding.UTF8.GetString(prefix));
    }

    [Fact]
    public async Task Zip_ForceZip64_ParsesBack()
    {
        string a = WriteTemp("a.txt", Encoding.UTF8.GetBytes("zip64"));
        string zipPath = Path.Combine(_dir, "z64.zip");
        await using (var fs = File.Create(zipPath))
        {
            await ZipArchive.RebuildAsync(null, new[]
            {
                new ZipRebuildItem { Name = "a.txt", ReplacementPath = a },
            }, fs, forceZip64: true);
        }
        await using var read = File.OpenRead(zipPath);
        var info = await ZipArchive.ReadAsync(read);
        Assert.True(info.IsZip64);
        var e = Assert.Single(info.Entries);
        Assert.Equal(5, e.Size);
        using var ms = new MemoryStream();
        await ZipArchive.ExtractAsync(read, e, ms);
        Assert.Equal("zip64", Encoding.UTF8.GetString(ms.ToArray()));
    }

    [Fact]
    public void Pak_DecodeEncodedEntry_NoneAndOodleMultiBlock()
    {
        // NONE: flags bit31+30 (offset/size 32-bit), blockCount 0, compression index 0
        var buf = new List<byte>();
        void U32(uint v) { byte[] b = new byte[4]; BinaryPrimitives.WriteUInt32LittleEndian(b, v); buf.AddRange(b); }
        U32((1u << 31) | (1u << 30));
        U32(12345); // offset
        U32(678);   // size
        var none = PakArchive.DecodeEncodedEntry(buf.ToArray(), 0, new[] { "NONE", "OODLE" });
        Assert.Equal("NONE", none.Compression);
        Assert.Equal(12345, none.Offset);
        Assert.Equal(678, none.Size);
        Assert.Equal(678, none.CompressedSize);

        // OODLE index 1, 3 blocks, blockSizeCode 2 (<<11 = 4096), offset/size/compressed 32-bit
        buf.Clear();
        uint flags = (1u << 31) | (1u << 30) | (1u << 29) | (1u << 23) | (3u << 6) | 2u;
        U32(flags);
        U32(1000);  // offset
        U32(9000);  // size
        U32(3000);  // compressed
        U32(1000); U32(1000); U32(1000); // block sizes
        var oodle = PakArchive.DecodeEncodedEntry(buf.ToArray(), 0, new[] { "NONE", "OODLE" });
        Assert.Equal("OODLE", oodle.Compression);
        Assert.Equal(4096, oodle.CompressionBlockSize);
        Assert.Equal(3, oodle.Blocks.Count);
        Assert.Equal(3000, oodle.Blocks.Sum(b => b.End - b.Start));
    }

    /// <summary>Dựng Pak tổng hợp bản lưu 12: 1 entry NONE trong FDI + index + footer 221 byte.</summary>
    private string BuildSyntheticPak(byte[] fileData)
    {
        var pak = new MemoryStream();
        // Entry serialized header tại offset 0: offset, compressed, size, compression(0), SHA1, encrypted, blockSize
        void U32(Stream s, uint v) { byte[] b = new byte[4]; BinaryPrimitives.WriteUInt32LittleEndian(b, v); s.Write(b); }
        void U64(Stream s, ulong v) { byte[] b = new byte[8]; BinaryPrimitives.WriteUInt64LittleEndian(b, v); s.Write(b); }
        void FString(Stream s, string text)
        {
            byte[] b = Encoding.UTF8.GetBytes(text + "\0");
            U32(s, (uint)b.Length);
            s.Write(b);
        }

        U64(pak, 0);
        U64(pak, (ulong)fileData.Length);
        U64(pak, (ulong)fileData.Length);
        U32(pak, 0);
        pak.Write(new byte[20]);
        pak.WriteByte(0);
        U32(pak, 0);
        long headerSize = pak.Position; // 53
        pak.Write(fileData);

        // Encoded entry: offset 0, size = fileData.Length (32-bit cả hai)
        var encoded = new MemoryStream();
        U32(encoded, (1u << 31) | (1u << 30));
        U32(encoded, 0);
        U32(encoded, (uint)fileData.Length);
        byte[] encodedBytes = encoded.ToArray();

        // FDI: 1 thư mục "Content/", 1 file "hello.txt" tại encoded offset 0
        var fdi = new MemoryStream();
        U32(fdi, 1);
        FString(fdi, "Content/");
        U32(fdi, 1);
        FString(fdi, "hello.txt");
        U32(fdi, 0);
        byte[] fdiBytes = fdi.ToArray();

        long indexOffset = pak.Position;
        // Index: mount, count, seed, hasPathIndex=0, hasFdi=1 (+offset/size/hash), encoded, notEncoded=0
        // FDI nằm sau index nên tính trước kích thước index.
        long indexSize = 4 + 10 + 4 + 8 + 4 + 4 + 8 + 8 + 20 + 4 + encodedBytes.Length + 4;
        long fdiOffset = indexOffset + indexSize;
        FString(pak, "../../../");
        U32(pak, 1);
        U64(pak, 0); // seed
        U32(pak, 0); // hasPathIndex
        U32(pak, 1); // hasFdi
        U64(pak, (ulong)fdiOffset);
        U64(pak, (ulong)fdiBytes.Length);
        pak.Write(new byte[20]);
        U32(pak, (uint)encodedBytes.Length);
        pak.Write(encodedBytes);
        U32(pak, 0); // notEncoded
        Assert.Equal(fdiOffset, pak.Position);
        pak.Write(fdiBytes);

        // Footer 221: GUID 16 + encrypted 1 + magic + version 12 + indexOffset + indexSize + SHA1 + 5*32 tên nén
        pak.Write(new byte[16]);
        pak.WriteByte(0);
        U32(pak, PakArchive.PakMagic);
        U32(pak, 12);
        U64(pak, (ulong)indexOffset);
        U64(pak, (ulong)indexSize);
        pak.Write(new byte[20]);
        foreach (string name in new[] { "OODLE", "", "", "", "" })
        {
            byte[] slot = new byte[32];
            Encoding.ASCII.GetBytes(name).CopyTo(slot, 0);
            pak.Write(slot);
        }
        Assert.Equal(53, headerSize);
        string path = Path.Combine(_dir, "synthetic.pak");
        File.WriteAllBytes(path, pak.ToArray());
        return path;
    }

    [Fact]
    public async Task Pak_SyntheticV12_ParseAndExtract()
    {
        byte[] data = Encoding.UTF8.GetBytes("nội dung trong pak");
        string pakPath = BuildSyntheticPak(data);
        await using var fs = File.OpenRead(pakPath);
        Assert.Equal(ArchiveKind.Pak, await ArchiveDetector.DetectAsync(fs));
        var info = await PakArchive.ReadAsync(fs);
        Assert.Equal(12, info.StoredVersion);
        Assert.Equal("../../../", info.MountPoint);
        var e = Assert.Single(info.Entries);
        Assert.Equal("Content/hello.txt", e.Path);
        Assert.Equal("NONE", e.Compression);
        Assert.Equal(data.Length, e.Size);
        using var ms = new MemoryStream();
        await PakArchive.ExtractAsync(fs, e, ms);
        Assert.Equal(data, ms.ToArray());
    }

    [Fact]
    public async Task RealObb_AndNestedPak_WhenEnvSet()
    {
        string? obb = Environment.GetEnvironmentVariable("REAL_OBB");
        if (string.IsNullOrEmpty(obb) || !File.Exists(obb)) return; // skip khi CI không có file thật

        await using var fs = File.OpenRead(obb);
        Assert.Equal(ArchiveKind.Zip, await ArchiveDetector.DetectAsync(fs));
        var info = await ZipArchive.ReadAsync(fs);
        Assert.Equal(104, info.Entries.Count);
        Assert.All(info.Entries, e => Assert.Equal((ushort)0, e.Method));
        var pakEntry = info.Entries.Single(e => e.Name.EndsWith(".pak", StringComparison.OrdinalIgnoreCase));
        Assert.Equal(65_897_818, pakEntry.Size);

        long dataOffset = await ZipArchive.GetDataOffsetAsync(fs, pakEntry);
        using var sub = new SubStream(fs, dataOffset, pakEntry.Size);
        var pak = await PakArchive.ReadAsync(sub);
        Assert.Equal(4667, pak.Entries.Count);
        Assert.Equal(2988, pak.Entries.Count(e => e.Compression == "NONE"));
        Assert.Equal(1679, pak.Entries.Count(e => e.Compression == "OODLE"));
        var text = pak.Entries.Single(e => e.Path.EndsWith("PortData/Text.json", StringComparison.Ordinal));
        Assert.Equal(1_499_066, text.Size);
        Assert.Equal(516_916, text.CompressedSize);
        Assert.Equal(23, text.Blocks.Count);
        await Assert.ThrowsAsync<NotSupportedException>(async () =>
            await PakArchive.ExtractAsync(sub, text, new MemoryStream()));
    }

    [Fact]
    public async Task RealPak_WhenEnvSet()
    {
        string? pakPath = Environment.GetEnvironmentVariable("REAL_PAK");
        if (string.IsNullOrEmpty(pakPath) || !File.Exists(pakPath)) return;

        await using var fs = File.OpenRead(pakPath);
        var pak = await PakArchive.ReadAsync(fs);
        Assert.Equal(12, pak.StoredVersion);
        Assert.Equal("../../../", pak.MountPoint);
        Assert.Equal(65_574_238, pak.IndexOffset);
        Assert.Equal(71_394, pak.IndexSize);
        Assert.Equal(4667, pak.Entries.Count);
    }
}
