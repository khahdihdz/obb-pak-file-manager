using System.Buffers.Binary;
using System.IO.Compression;
using System.Text;

namespace ObbPakManager.Core;

public sealed record PakBlock(long Start, long End);

public sealed class PakEntryInfo
{
    public required string Path { get; init; }
    public long Offset { get; init; }
    public long Size { get; init; }
    public long CompressedSize { get; init; }
    /// <summary>NONE | ZLIB | GZIP | OODLE | UNKNOWN(n)</summary>
    public required string Compression { get; init; }
    public bool Encrypted { get; init; }
    public long CompressionBlockSize { get; init; }
    public IReadOnlyList<PakBlock> Blocks { get; init; } = Array.Empty<PakBlock>();
    /// <summary>Kích thước header entry serialized tại Offset (dữ liệu bắt đầu sau đó).</summary>
    public long HeaderSize { get; init; }
    public string Extension => System.IO.Path.GetExtension(Path).ToLowerInvariant();
}

public sealed class PakInfo
{
    public int StoredVersion { get; init; }
    public string MountPoint { get; init; } = "";
    public long IndexOffset { get; init; }
    public long IndexSize { get; init; }
    public bool EncryptedIndex { get; init; }
    public IReadOnlyList<string> CompressionMethods { get; init; } = Array.Empty<string>();
    public required IReadOnlyList<PakEntryInfo> Entries { get; init; }
}

/// <summary>
/// Parser Unreal Engine .pak (chỉ đọc). Footer ở cuối file; từ bản lưu 10 index chứa
/// encoded entries + Full Directory Index; tên file trong FDI là UTF-8 từ bản lưu 12.
/// </summary>
public static class PakArchive
{
    public const uint PakMagic = 0x5A6F12E1;
    public const string OodleMessage =
        "Entry này nén bằng Oodle. Công cụ không giải nén được Oodle (thư viện Oodle là mã native đóng), " +
        "nên chỉ xem được metadata, không trích xuất giả.";

    private sealed class Reader
    {
        private readonly byte[] _buf;
        public int Pos;

        public Reader(byte[] buf) => _buf = buf;

        private void Ensure(int count)
        {
            if (Pos < 0 || Pos + count > _buf.Length)
                throw new InvalidDataException("Index Pak bị cắt cụt hoặc hỏng.");
        }

        public byte U8() { Ensure(1); return _buf[Pos++]; }
        public uint U32() { Ensure(4); uint v = BinaryPrimitives.ReadUInt32LittleEndian(_buf.AsSpan(Pos)); Pos += 4; return v; }
        public int I32() { Ensure(4); int v = BinaryPrimitives.ReadInt32LittleEndian(_buf.AsSpan(Pos)); Pos += 4; return v; }
        public long U64() { Ensure(8); long v = (long)BinaryPrimitives.ReadUInt64LittleEndian(_buf.AsSpan(Pos)); Pos += 8; return v; }

        public byte[] Bytes(int count)
        {
            Ensure(count);
            byte[] b = _buf.AsSpan(Pos, count).ToArray();
            Pos += count;
            return b;
        }

        public void Skip(int count) { Ensure(count); Pos += count; }

        /// <summary>FString: i32 độ dài; &gt;0 = byte ANSI/UTF-8 (gồm NUL), &lt;0 = UTF-16LE.</summary>
        public string FString()
        {
            int len = I32();
            if (len == 0) return "";
            if (len > 0)
            {
                byte[] b = Bytes(len);
                return Encoding.UTF8.GetString(b).TrimEnd('\0');
            }
            byte[] u = Bytes(-len * 2);
            return Encoding.Unicode.GetString(u).TrimEnd('\0');
        }
    }

    public static long SerializedEntrySize(string compression, int blockCount)
    {
        // offset+compressed+size (24) + compression index (4) + SHA1 (20)
        // + [block count + blocks nếu nén] + encrypted (1) + block size (4)
        long size = 24 + 4 + 20;
        if (compression != "NONE") size += 4 + 16L * blockCount;
        size += 1 + 4;
        return size;
    }

    /// <summary>Giải mã một encoded entry (định dạng từ bản lưu &gt;= 10). Path để trống, caller gán.</summary>
    public static PakEntryInfo DecodeEncodedEntry(
        byte[] encoded, int start, IReadOnlyList<string> compressionMethods)
    {
        var r = new Reader(encoded) { Pos = start };
        uint flags = r.U32();
        int compressionIndex = (int)((flags >> 23) & 0x3F);
        string compression = compressionIndex < compressionMethods.Count
            ? compressionMethods[compressionIndex]
            : $"UNKNOWN({compressionIndex})";
        bool encrypted = (flags & (1u << 22)) != 0;
        int blockCount = (int)((flags >> 6) & 0xFFFF);
        uint blockSizeCode = flags & 0x3F;
        long compressionBlockSize = blockSizeCode == 0x3F ? r.U32() : blockSizeCode << 11;
        long Varint(int bit) => (flags & (1u << bit)) != 0 ? r.U32() : r.U64();
        long offset = Varint(31);
        long size = Varint(30);
        long compressedSize = compression == "NONE" ? size : Varint(29);
        long headerSize = SerializedEntrySize(compression, blockCount);
        var blocks = new List<PakBlock>();
        if (blockCount == 1 && !encrypted)
        {
            blocks.Add(new PakBlock(headerSize, headerSize + compressedSize));
        }
        else if (blockCount > 0)
        {
            long index = headerSize;
            for (int i = 0; i < blockCount; i++)
            {
                long blockSize = r.U32();
                blocks.Add(new PakBlock(index, index + blockSize));
                index += encrypted ? (blockSize + 15) & ~15L : blockSize;
            }
        }
        return new PakEntryInfo
        {
            Path = "",
            Offset = offset,
            Size = size,
            CompressedSize = compressedSize,
            Compression = compression,
            Encrypted = encrypted,
            CompressionBlockSize = compressionBlockSize,
            Blocks = blocks,
            HeaderSize = headerSize,
        };
    }

    private static PakEntryInfo ReadFullEntry(Reader r, int storedVersion, string path)
    {
        long offset = r.U64();
        long compressedSize = r.U64();
        long size = r.U64();
        uint compRaw = r.U32();
        string compression = compRaw switch
        {
            0 => "NONE",
            1 => "ZLIB",
            2 => "GZIP",
            3 => "OODLE",
            _ => $"UNKNOWN({compRaw})",
        };
        if (storedVersion == 1) r.Skip(8); // timestamp
        r.Skip(20); // SHA1
        var blocks = new List<PakBlock>();
        bool encrypted = false;
        long compressionBlockSize = 0;
        if (storedVersion >= 3)
        {
            if (compression != "NONE")
            {
                uint n = r.U32();
                if (n > 1_000_000) throw new InvalidDataException("Số block nén trong Pak không hợp lệ.");
                for (uint i = 0; i < n; i++)
                    blocks.Add(new PakBlock(r.U64(), r.U64()));
            }
            encrypted = r.U8() != 0;
            compressionBlockSize = r.U32();
        }
        return new PakEntryInfo
        {
            Path = path,
            Offset = offset,
            Size = size,
            CompressedSize = compressedSize,
            Compression = compression,
            Encrypted = encrypted,
            CompressionBlockSize = compressionBlockSize,
            Blocks = blocks,
            HeaderSize = SerializedEntrySize(compression, blocks.Count),
        };
    }

    private sealed record Footer(
        int StoredVersion, long IndexOffset, long IndexSize,
        bool EncryptedIndex, List<string> CompressionMethods);

    private static async Task<Footer?> TryReadFooterAsync(Stream stream, CancellationToken cancellationToken)
    {
        if (!stream.CanSeek) return null;
        // Kích thước footer theo bản: 221 (>=8B trừ 9), 222 (9), 189 (8A), 61 (7), 45 (4-6), 44 (<4)
        int[] candidates = { 221, 222, 189, 61, 45, 44 };
        int tailLen = (int)Math.Min(stream.Length, 222);
        if (tailLen < 44) return null;
        byte[] tail = await StreamCopy.ReadExactAtAsync(stream, stream.Length - tailLen, tailLen, cancellationToken)
            .ConfigureAwait(false);
        long tailStart = stream.Length - tailLen;
        int At(long absPos) => (int)(absPos - tailStart);

        foreach (int footerSize in candidates)
        {
            if (stream.Length < footerSize) continue;
            long start = stream.Length - footerSize;
            // GUID 16 byte (bản >=7) + cờ mã hoá 1 byte (bản >=4) đứng trước magic.
            int prefix = footerSize >= 61 ? 17 : footerSize == 45 ? 1 : 0;
            int magicPos = At(start + prefix);
            if (magicPos < 0 || magicPos + 4 > tail.Length) continue;
            if (BinaryPrimitives.ReadUInt32LittleEndian(tail.AsSpan(magicPos)) != PakMagic) continue;
            int p = magicPos + 4;
            if (p + 4 + 8 + 8 + 20 > tail.Length) continue;
            int storedVersion = (int)BinaryPrimitives.ReadUInt32LittleEndian(tail.AsSpan(p)); p += 4;
            long indexOffset = (long)BinaryPrimitives.ReadUInt64LittleEndian(tail.AsSpan(p)); p += 8;
            long indexSize = (long)BinaryPrimitives.ReadUInt64LittleEndian(tail.AsSpan(p)); p += 8;
            p += 20; // SHA1 index
            if (footerSize == 222) p += 1; // isFrozen (bản 9)
            var methods = new List<string> { "NONE" };
            int nameSlots = footerSize == 189 ? 4 : footerSize >= 221 ? 5 : 0;
            for (int i = 0; i < nameSlots && p + 32 <= tail.Length; i++)
            {
                string name = Encoding.ASCII.GetString(tail, p, 32).Split('\0')[0].Trim().ToUpperInvariant();
                p += 32;
                if (name.Length > 0) methods.Add(name);
            }
            bool encryptedIndex = prefix >= 1 && tail[At(start + prefix - 1)] != 0;
            if (indexOffset < 0 || indexSize <= 0 || indexOffset + indexSize > stream.Length) continue;
            return new Footer(storedVersion, indexOffset, indexSize, encryptedIndex, methods);
        }
        return null;
    }

    public static async Task<bool> IsPakAsync(Stream stream, CancellationToken cancellationToken = default)
        => await TryReadFooterAsync(stream, cancellationToken).ConfigureAwait(false) is not null;

    public static async Task<PakInfo> ReadAsync(Stream stream, CancellationToken cancellationToken = default)
    {
        var footer = await TryReadFooterAsync(stream, cancellationToken).ConfigureAwait(false)
            ?? throw new InvalidDataException("Không tìm thấy footer Pak (magic 0x5A6F12E1) — không phải file .pak hợp lệ.");
        if (footer.EncryptedIndex)
            throw new NotSupportedException("Index của Pak bị mã hoá (cần khoá AES) — công cụ không hỗ trợ mở Pak mã hoá index.");
        if (footer.IndexSize > 512L * 1024 * 1024)
            throw new InvalidDataException("Index Pak quá lớn (>512 MB).");

        byte[] indexBuf = await StreamCopy.ReadExactAtAsync(
            stream, footer.IndexOffset, (int)footer.IndexSize, cancellationToken).ConfigureAwait(false);
        var r = new Reader(indexBuf);
        string mountPoint = r.FString();
        uint entryCount = r.U32();
        var entries = new List<PakEntryInfo>();

        if (footer.StoredVersion >= 10)
        {
            r.Skip(8); // path hash seed
            uint hasPathIndex = r.U32();
            if (hasPathIndex != 0) r.Skip(8 + 8 + 20);
            uint hasFdi = r.U32();
            long fdiOffset = 0, fdiSize = 0;
            if (hasFdi != 0)
            {
                fdiOffset = r.U64();
                fdiSize = r.U64();
                r.Skip(20);
            }
            int encodedSize = r.I32();
            if (encodedSize < 0) throw new InvalidDataException("Encoded entries của Pak không hợp lệ.");
            byte[] encoded = r.Bytes(encodedSize);
            uint notEncodedCount = r.U32();
            var notEncoded = new List<PakEntryInfo>();
            for (uint i = 0; i < notEncodedCount; i++)
                notEncoded.Add(ReadFullEntry(r, footer.StoredVersion, ""));

            if (hasFdi == 0)
                throw new InvalidDataException("Pak không có Full Directory Index — không lấy được tên file.");
            if (fdiSize > 512L * 1024 * 1024)
                throw new InvalidDataException("Full Directory Index quá lớn (>512 MB).");
            byte[] fdiBuf = await StreamCopy.ReadExactAtAsync(stream, fdiOffset, (int)fdiSize, cancellationToken)
                .ConfigureAwait(false);
            var fr = new Reader(fdiBuf);
            uint dirCount = fr.U32();
            for (uint d = 0; d < dirCount; d++)
            {
                string dir = fr.FString();
                uint fileCount = fr.U32();
                for (uint f = 0; f < fileCount; f++)
                {
                    // Từ bản lưu 12 tên file trong FDI là UTF-8 string; FString đọc cùng định dạng độ dài.
                    string fileName = fr.FString();
                    int encodedOffset = fr.I32();
                    string path = dir.TrimStart('/') + fileName;
                    PakEntryInfo e;
                    if (encodedOffset >= 0)
                    {
                        e = DecodeEncodedEntry(encoded, encodedOffset, footer.CompressionMethods);
                    }
                    else
                    {
                        int idx = -encodedOffset - 1;
                        if (idx < 0 || idx >= notEncoded.Count)
                            throw new InvalidDataException($"Encoded offset không hợp lệ cho {path}");
                        e = notEncoded[idx];
                    }
                    entries.Add(new PakEntryInfo
                    {
                        Path = path,
                        Offset = e.Offset,
                        Size = e.Size,
                        CompressedSize = e.CompressedSize,
                        Compression = e.Compression,
                        Encrypted = e.Encrypted,
                        CompressionBlockSize = e.CompressionBlockSize,
                        Blocks = e.Blocks,
                        HeaderSize = e.HeaderSize,
                    });
                }
            }
        }
        else
        {
            for (uint i = 0; i < entryCount; i++)
            {
                string path = r.FString();
                entries.Add(ReadFullEntry(r, footer.StoredVersion, path));
            }
        }

        entries.Sort((a, b) => string.Compare(a.Path, b.Path, StringComparison.OrdinalIgnoreCase));
        return new PakInfo
        {
            StoredVersion = footer.StoredVersion,
            MountPoint = mountPoint,
            IndexOffset = footer.IndexOffset,
            IndexSize = footer.IndexSize,
            EncryptedIndex = footer.EncryptedIndex,
            CompressionMethods = footer.CompressionMethods,
            Entries = entries,
        };
    }

    private static List<(long Start, long End)> DataRanges(PakEntryInfo entry)
    {
        if (entry.Blocks.Count > 0)
            return entry.Blocks.Select(b => (entry.Offset + b.Start, entry.Offset + b.End)).ToList();
        long start = entry.Offset + entry.HeaderSize;
        return new List<(long, long)> { (start, start + entry.CompressedSize) };
    }

    private static void EnsureExtractable(PakEntryInfo entry)
    {
        if (entry.Encrypted)
            throw new NotSupportedException($"\"{entry.Path}\" bị mã hoá — không trích xuất được.");
        if (entry.Compression == "OODLE")
            throw new NotSupportedException(OodleMessage);
        if (entry.Compression is not ("NONE" or "ZLIB" or "GZIP"))
            throw new NotSupportedException($"Không hỗ trợ nén {entry.Compression} của \"{entry.Path}\".");
    }

    /// <summary>Trích xuất entry Pak theo stream. NONE/ZLIB/GZIP được; Oodle ném NotSupportedException rõ ràng.</summary>
    public static async Task ExtractAsync(
        Stream source, PakEntryInfo entry, Stream destination,
        IProgress<ArchiveProgress>? progress = null, CancellationToken cancellationToken = default)
    {
        EnsureExtractable(entry);
        long written = 0;
        foreach (var (start, end) in DataRanges(entry))
        {
            if (start < 0 || end < start || end > source.Length)
                throw new InvalidDataException($"Dữ liệu entry Pak vượt quá kích thước file: {entry.Path}");
            using var raw = new SubStream(source, start, end - start);
            if (entry.Compression == "NONE")
            {
                long before = written;
                await StreamCopy.CopyExactAsync(raw, destination, end - start,
                    copied =>
                    {
                        written = before + copied;
                        progress?.Report(new ArchiveProgress(written, entry.Size, entry.Path));
                    },
                    cancellationToken).ConfigureAwait(false);
                written = before + (end - start);
            }
            else
            {
                Stream decompress = entry.Compression == "ZLIB"
                    ? new ZLibStream(raw, CompressionMode.Decompress, leaveOpen: true)
                    : new GZipStream(raw, CompressionMode.Decompress, leaveOpen: true);
                await using (decompress.ConfigureAwait(false))
                {
                    byte[] buffer = new byte[StreamCopy.BufferSize];
                    int read;
                    while ((read = await decompress.ReadAsync(buffer, cancellationToken).ConfigureAwait(false)) > 0)
                    {
                        await destination.WriteAsync(buffer.AsMemory(0, read), cancellationToken).ConfigureAwait(false);
                        written += read;
                        progress?.Report(new ArchiveProgress(written, entry.Size, entry.Path));
                    }
                }
            }
        }
        if (written != entry.Size)
            throw new InvalidDataException($"Kích thước trích xuất không khớp: {entry.Path} ({written} != {entry.Size}).");
    }

    /// <summary>Đọc tối đa maxBytes đầu của dữ liệu đã giải nén (xem trước).</summary>
    public static async Task<byte[]> ReadPrefixAsync(
        Stream source, PakEntryInfo entry, int maxBytes, CancellationToken cancellationToken = default)
    {
        EnsureExtractable(entry);
        using var ms = new MemoryStream();
        foreach (var (start, end) in DataRanges(entry))
        {
            if (ms.Length >= maxBytes) break;
            using var raw = new SubStream(source, start, end - start);
            if (entry.Compression == "NONE")
            {
                await StreamCopy.CopyUpToAsync(raw, ms, maxBytes - ms.Length, cancellationToken)
                    .ConfigureAwait(false);
            }
            else
            {
                Stream decompress = entry.Compression == "ZLIB"
                    ? new ZLibStream(raw, CompressionMode.Decompress, leaveOpen: true)
                    : new GZipStream(raw, CompressionMode.Decompress, leaveOpen: true);
                await using (decompress.ConfigureAwait(false))
                {
                    await StreamCopy.CopyUpToAsync(decompress, ms, maxBytes - ms.Length, cancellationToken)
                        .ConfigureAwait(false);
                }
            }
        }
        return ms.ToArray();
    }
}

/// <summary>Nhận diện loại archive theo magic/footer, không theo đuôi file.</summary>
public static class ArchiveDetector
{
    public static async Task<ArchiveKind> DetectAsync(Stream stream, CancellationToken cancellationToken = default)
    {
        if (await ZipArchive.IsZipAsync(stream, cancellationToken).ConfigureAwait(false))
            return ArchiveKind.Zip;
        if (await PakArchive.IsPakAsync(stream, cancellationToken).ConfigureAwait(false))
            return ArchiveKind.Pak;
        return ArchiveKind.Unknown;
    }
}
