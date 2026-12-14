using System.Buffers.Binary;
using System.IO.Compression;
using System.Text;

namespace ObbPakManager.Core;

public sealed class ZipEntryInfo
{
    public required string Name { get; init; }
    public ushort Method { get; init; }
    public ushort Flags { get; init; }
    public uint Crc { get; init; }
    public long CompressedSize { get; init; }
    public long Size { get; init; }
    public long LocalOffset { get; init; }
    public ushort ModTime { get; init; }
    public ushort ModDate { get; init; }
    public uint ExternalAttrs { get; init; }
    public ushort InternalAttrs { get; init; }
    public ushort VersionMadeBy { get; init; }
    public string Comment { get; init; } = "";

    public bool IsDirectory => Name.EndsWith('/');
    public bool Encrypted => (Flags & 1) != 0;
    public string MethodName => ZipArchive.MethodName(Method);
    public string Extension => Path.GetExtension(Name).ToLowerInvariant();
}

public sealed class ZipInfo
{
    public required IReadOnlyList<ZipEntryInfo> Entries { get; init; }
    public string Comment { get; init; } = "";
    public bool IsZip64 { get; init; }
    public long CentralOffset { get; init; }
    public long CentralSize { get; init; }
}

/// <summary>Một mục trong lần dựng lại ZIP: giữ entry gốc, hoặc thay/thêm bằng file trên đĩa (lưu Stored).</summary>
public sealed class ZipRebuildItem
{
    public required string Name { get; init; }
    public ZipEntryInfo? Original { get; init; }
    public string? ReplacementPath { get; init; }
    public DateTime? LastModified { get; init; }
}

/// <summary>
/// Đọc/ghi ZIP (kể cả ZIP64) theo stream: chỉ đọc đuôi file + central directory,
/// chép dữ liệu theo chunk nên xử lý được file 1,6 GB mà không nạp vào RAM.
/// </summary>
public static class ZipArchive
{
    private const uint U32Max = 0xFFFF_FFFF;
    private const long MaxCentralSize = 512L * 1024 * 1024;

    public static string MethodName(ushort method) => method switch
    {
        0 => "Stored",
        8 => "Deflate",
        9 => "Deflate64",
        12 => "BZIP2",
        14 => "LZMA",
        93 => "Zstandard",
        95 => "XZ",
        _ => $"Method {method}",
    };

    private static string DecodeName(ReadOnlySpan<byte> bytes, ushort flags)
    {
        if ((flags & 0x0800) != 0)
            return Encoding.UTF8.GetString(bytes);
        try
        {
            return new UTF8Encoding(false, true).GetString(bytes);
        }
        catch (DecoderFallbackException)
        {
            return Encoding.Latin1.GetString(bytes);
        }
    }

    /// <summary>Có End of Central Directory ở đuôi file hay không (nhận diện ZIP theo magic).</summary>
    public static async Task<bool> IsZipAsync(Stream stream, CancellationToken cancellationToken = default)
    {
        if (!stream.CanSeek || stream.Length < 22) return false;
        int tailSize = (int)Math.Min(stream.Length, 65536 + 22);
        byte[] tail = await StreamCopy.ReadExactAtAsync(stream, stream.Length - tailSize, tailSize, cancellationToken)
            .ConfigureAwait(false);
        for (int i = tail.Length - 22; i >= 0; i--)
        {
            if (BinaryPrimitives.ReadUInt32LittleEndian(tail.AsSpan(i)) != 0x06054B50) continue;
            int commentLen = BinaryPrimitives.ReadUInt16LittleEndian(tail.AsSpan(i + 20));
            if (i + 22 + commentLen == tail.Length) return true;
        }
        return false;
    }

    public static async Task<ZipInfo> ReadAsync(Stream stream, CancellationToken cancellationToken = default)
    {
        if (!stream.CanSeek)
            throw new ArgumentException("Stream phải seek được.", nameof(stream));
        if (stream.Length < 22)
            throw new InvalidDataException("File quá nhỏ, không phải ZIP hợp lệ.");

        int tailSize = (int)Math.Min(stream.Length, 65536 + 22 + 20 + 56);
        long tailStart = stream.Length - tailSize;
        byte[] tail = await StreamCopy.ReadExactAtAsync(stream, tailStart, tailSize, cancellationToken)
            .ConfigureAwait(false);

        int eocd = -1;
        for (int i = tail.Length - 22; i >= 0; i--)
        {
            if (BinaryPrimitives.ReadUInt32LittleEndian(tail.AsSpan(i)) != 0x06054B50) continue;
            int commentLen = BinaryPrimitives.ReadUInt16LittleEndian(tail.AsSpan(i + 20));
            if (i + 22 + commentLen == tail.Length) { eocd = i; break; }
        }
        if (eocd < 0)
            throw new InvalidDataException("Không tìm thấy End of Central Directory — không phải ZIP (hoặc file bị cắt cụt).");

        long count = BinaryPrimitives.ReadUInt16LittleEndian(tail.AsSpan(eocd + 10));
        long centralSize = BinaryPrimitives.ReadUInt32LittleEndian(tail.AsSpan(eocd + 12));
        long centralOffset = BinaryPrimitives.ReadUInt32LittleEndian(tail.AsSpan(eocd + 16));
        int eocdCommentLen = BinaryPrimitives.ReadUInt16LittleEndian(tail.AsSpan(eocd + 20));
        string comment = Encoding.UTF8.GetString(tail, eocd + 22, eocdCommentLen);
        bool isZip64 = false;

        bool needs64 = count == 0xFFFF || centralSize == U32Max || centralOffset == U32Max;
        if (eocd >= 20 && BinaryPrimitives.ReadUInt32LittleEndian(tail.AsSpan(eocd - 20)) == 0x07064B50)
        {
            long recOffset = (long)BinaryPrimitives.ReadUInt64LittleEndian(tail.AsSpan(eocd - 20 + 8));
            byte[] rec = await StreamCopy.ReadExactAtAsync(stream, recOffset, 56, cancellationToken)
                .ConfigureAwait(false);
            if (BinaryPrimitives.ReadUInt32LittleEndian(rec) != 0x06064B50)
                throw new InvalidDataException("ZIP64 End of Central Directory không hợp lệ.");
            count = (long)BinaryPrimitives.ReadUInt64LittleEndian(rec.AsSpan(32));
            centralSize = (long)BinaryPrimitives.ReadUInt64LittleEndian(rec.AsSpan(40));
            centralOffset = (long)BinaryPrimitives.ReadUInt64LittleEndian(rec.AsSpan(48));
            isZip64 = true;
        }
        else if (needs64)
        {
            throw new InvalidDataException("ZIP cần ZIP64 nhưng thiếu ZIP64 locator.");
        }

        if (centralOffset < 0 || centralSize < 0 || centralOffset + centralSize > stream.Length)
            throw new InvalidDataException("Central directory vượt quá kích thước file.");
        if (centralSize > MaxCentralSize)
            throw new InvalidDataException("Central directory quá lớn (>512 MB), từ chối đọc vào RAM.");
        if (count < 0 || count > 10_000_000)
            throw new InvalidDataException("Số entry trong ZIP không hợp lệ.");

        byte[] cd = await StreamCopy.ReadExactAtAsync(stream, centralOffset, (int)centralSize, cancellationToken)
            .ConfigureAwait(false);
        var entries = new List<ZipEntryInfo>((int)Math.Min(count, 1_000_000));
        int p = 0;
        for (long i = 0; i < count; i++)
        {
            if (p + 46 > cd.Length || BinaryPrimitives.ReadUInt32LittleEndian(cd.AsSpan(p)) != 0x02014B50)
                throw new InvalidDataException($"Central directory hỏng tại entry {i}.");
            ushort versionMadeBy = BinaryPrimitives.ReadUInt16LittleEndian(cd.AsSpan(p + 4));
            ushort flags = BinaryPrimitives.ReadUInt16LittleEndian(cd.AsSpan(p + 8));
            ushort method = BinaryPrimitives.ReadUInt16LittleEndian(cd.AsSpan(p + 10));
            ushort modTime = BinaryPrimitives.ReadUInt16LittleEndian(cd.AsSpan(p + 12));
            ushort modDate = BinaryPrimitives.ReadUInt16LittleEndian(cd.AsSpan(p + 14));
            uint crc = BinaryPrimitives.ReadUInt32LittleEndian(cd.AsSpan(p + 16));
            long compressedSize = BinaryPrimitives.ReadUInt32LittleEndian(cd.AsSpan(p + 20));
            long size = BinaryPrimitives.ReadUInt32LittleEndian(cd.AsSpan(p + 24));
            int nameLen = BinaryPrimitives.ReadUInt16LittleEndian(cd.AsSpan(p + 28));
            int extraLen = BinaryPrimitives.ReadUInt16LittleEndian(cd.AsSpan(p + 30));
            int entryCommentLen = BinaryPrimitives.ReadUInt16LittleEndian(cd.AsSpan(p + 32));
            ushort internalAttrs = BinaryPrimitives.ReadUInt16LittleEndian(cd.AsSpan(p + 36));
            uint externalAttrs = BinaryPrimitives.ReadUInt32LittleEndian(cd.AsSpan(p + 38));
            long localOffset = BinaryPrimitives.ReadUInt32LittleEndian(cd.AsSpan(p + 42));
            if (p + 46 + nameLen + extraLen + entryCommentLen > cd.Length)
                throw new InvalidDataException($"Central directory hỏng tại entry {i} (độ dài vượt vùng).");
            string name = DecodeName(cd.AsSpan(p + 46, nameLen), flags);
            int extraStart = p + 46 + nameLen;
            int extraEnd = extraStart + extraLen;
            int q = extraStart;
            while (q + 4 <= extraEnd)
            {
                ushort tag = BinaryPrimitives.ReadUInt16LittleEndian(cd.AsSpan(q));
                int len = BinaryPrimitives.ReadUInt16LittleEndian(cd.AsSpan(q + 2));
                if (q + 4 + len > extraEnd) break;
                if (tag == 0x0001)
                {
                    int r = q + 4;
                    // Thứ tự ZIP64 extra: size, compressedSize, localOffset, disk — chỉ khi trường tương ứng là sentinel.
                    if (size == U32Max) { size = (long)BinaryPrimitives.ReadUInt64LittleEndian(cd.AsSpan(r)); r += 8; }
                    if (compressedSize == U32Max) { compressedSize = (long)BinaryPrimitives.ReadUInt64LittleEndian(cd.AsSpan(r)); r += 8; }
                    if (localOffset == U32Max) { localOffset = (long)BinaryPrimitives.ReadUInt64LittleEndian(cd.AsSpan(r)); r += 8; }
                    isZip64 = true;
                }
                q += 4 + len;
            }
            string entryComment = Encoding.UTF8.GetString(cd, extraEnd, entryCommentLen);
            entries.Add(new ZipEntryInfo
            {
                Name = name,
                Method = method,
                Flags = flags,
                Crc = crc,
                CompressedSize = compressedSize,
                Size = size,
                LocalOffset = localOffset,
                ModTime = modTime,
                ModDate = modDate,
                ExternalAttrs = externalAttrs,
                InternalAttrs = internalAttrs,
                VersionMadeBy = versionMadeBy,
                Comment = entryComment,
            });
            p = extraEnd + entryCommentLen;
        }

        return new ZipInfo
        {
            Entries = entries,
            Comment = comment,
            IsZip64 = isZip64,
            CentralOffset = centralOffset,
            CentralSize = centralSize,
        };
    }

    /// <summary>Vị trí bắt đầu dữ liệu nén của entry (đọc local header).</summary>
    public static async Task<long> GetDataOffsetAsync(
        Stream stream, ZipEntryInfo entry, CancellationToken cancellationToken = default)
    {
        byte[] head = await StreamCopy.ReadExactAtAsync(stream, entry.LocalOffset, 30, cancellationToken)
            .ConfigureAwait(false);
        if (BinaryPrimitives.ReadUInt32LittleEndian(head) != 0x04034B50)
            throw new InvalidDataException($"Local header hỏng: {entry.Name}");
        int nameLen = BinaryPrimitives.ReadUInt16LittleEndian(head.AsSpan(26));
        int extraLen = BinaryPrimitives.ReadUInt16LittleEndian(head.AsSpan(28));
        long dataOffset = entry.LocalOffset + 30 + nameLen + extraLen;
        if (dataOffset + entry.CompressedSize > stream.Length)
            throw new InvalidDataException($"Dữ liệu entry vượt quá kích thước file: {entry.Name}");
        return dataOffset;
    }

    private static void EnsureExtractable(ZipEntryInfo entry)
    {
        if (entry.Encrypted)
            throw new NotSupportedException($"\"{entry.Name}\" bị mã hoá — công cụ không giải mã ZIP có mật khẩu.");
        if (entry.Method is not (0 or 8))
            throw new NotSupportedException($"Không hỗ trợ phương pháp nén {MethodName(entry.Method)} của \"{entry.Name}\".");
    }

    /// <summary>Trích xuất entry theo stream sang destination. Chỉ hỗ trợ Stored/Deflate, không mã hoá.</summary>
    public static async Task ExtractAsync(
        Stream source, ZipEntryInfo entry, Stream destination,
        IProgress<ArchiveProgress>? progress = null, CancellationToken cancellationToken = default)
    {
        EnsureExtractable(entry);
        long dataOffset = await GetDataOffsetAsync(source, entry, cancellationToken).ConfigureAwait(false);
        using var raw = new SubStream(source, dataOffset, entry.CompressedSize);
        if (entry.Method == 0)
        {
            await StreamCopy.CopyExactAsync(raw, destination, entry.Size,
                copied => progress?.Report(new ArchiveProgress(copied, entry.Size, entry.Name)),
                cancellationToken).ConfigureAwait(false);
        }
        else
        {
            await using var deflate = new DeflateStream(raw, CompressionMode.Decompress, leaveOpen: true);
            long copied = 0;
            byte[] buffer = new byte[StreamCopy.BufferSize];
            int read;
            while ((read = await deflate.ReadAsync(buffer, cancellationToken).ConfigureAwait(false)) > 0)
            {
                await destination.WriteAsync(buffer.AsMemory(0, read), cancellationToken).ConfigureAwait(false);
                copied += read;
                progress?.Report(new ArchiveProgress(copied, entry.Size, entry.Name));
            }
            if (copied != entry.Size)
                throw new InvalidDataException($"Kích thước giải nén không khớp: {entry.Name} ({copied} != {entry.Size}).");
        }
    }

    /// <summary>Đọc tối đa maxBytes đầu của dữ liệu đã giải nén (xem trước), không đọc toàn bộ entry lớn.</summary>
    public static async Task<byte[]> ReadPrefixAsync(
        Stream source, ZipEntryInfo entry, int maxBytes, CancellationToken cancellationToken = default)
    {
        EnsureExtractable(entry);
        long dataOffset = await GetDataOffsetAsync(source, entry, cancellationToken).ConfigureAwait(false);
        using var raw = new SubStream(source, dataOffset, entry.CompressedSize);
        using var ms = new MemoryStream();
        if (entry.Method == 0)
        {
            await StreamCopy.CopyUpToAsync(raw, ms, Math.Min(maxBytes, entry.Size), cancellationToken)
                .ConfigureAwait(false);
        }
        else
        {
            await using var deflate = new DeflateStream(raw, CompressionMode.Decompress, leaveOpen: true);
            await StreamCopy.CopyUpToAsync(deflate, ms, maxBytes, cancellationToken).ConfigureAwait(false);
        }
        return ms.ToArray();
    }

    public static async Task<(bool Ok, uint Actual)> VerifyCrcAsync(
        Stream source, ZipEntryInfo entry,
        IProgress<ArchiveProgress>? progress = null, CancellationToken cancellationToken = default)
    {
        EnsureExtractable(entry);
        long dataOffset = await GetDataOffsetAsync(source, entry, cancellationToken).ConfigureAwait(false);
        using var raw = new SubStream(source, dataOffset, entry.CompressedSize);
        Stream data = entry.Method == 8
            ? new DeflateStream(raw, CompressionMode.Decompress, leaveOpen: true)
            : raw;
        try
        {
            uint actual = await Crc32.ComputeAsync(data,
                bytes => progress?.Report(new ArchiveProgress(bytes, entry.Size, entry.Name)),
                cancellationToken).ConfigureAwait(false);
            return (actual == entry.Crc, actual);
        }
        finally
        {
            if (!ReferenceEquals(data, raw)) await data.DisposeAsync().ConfigureAwait(false);
        }
    }

    public static DateTime DosToDateTime(ushort time, ushort date)
    {
        int year = ((date >> 9) & 0x7F) + 1980;
        int month = Math.Clamp((date >> 5) & 0x0F, 1, 12);
        int day = Math.Clamp(date & 0x1F, 1, 31);
        try
        {
            return new DateTime(year, month, day, (time >> 11) & 0x1F, (time >> 5) & 0x3F, (time & 0x1F) * 2);
        }
        catch (ArgumentOutOfRangeException)
        {
            return new DateTime(1980, 1, 1);
        }
    }

    private static (ushort Time, ushort Date) ToDosDateTime(DateTime dt)
    {
        int year = Math.Max(1980, dt.Year);
        ushort time = (ushort)((dt.Hour << 11) | (dt.Minute << 5) | (dt.Second / 2));
        ushort date = (ushort)(((year - 1980) << 9) | (dt.Month << 5) | dt.Day);
        return (time, date);
    }

    private sealed class Prepared
    {
        public required ZipRebuildItem Item;
        public required byte[] NameBytes;
        public uint Crc;
        public long Size;
        public long CompressedSize;
        public ushort Method;
        public ushort ModTime;
        public ushort ModDate;
        public uint ExternalAttrs;
        public ushort VersionMadeBy;
        public ushort InternalAttrs;
        public string Comment = "";
        public long LocalOffset;
    }

    private static byte[] Zip64Extra(params long[] values)
    {
        byte[] extra = new byte[4 + values.Length * 8];
        BinaryPrimitives.WriteUInt16LittleEndian(extra, 0x0001);
        BinaryPrimitives.WriteUInt16LittleEndian(extra.AsSpan(2), (ushort)(values.Length * 8));
        for (int i = 0; i < values.Length; i++)
            BinaryPrimitives.WriteUInt64LittleEndian(extra.AsSpan(4 + i * 8), (ulong)values[i]);
        return extra;
    }

    /// <summary>
    /// Dựng lại ZIP theo stream: entry gốc chép nguyên byte nén theo chunk,
    /// entry mới/thay thế lưu Stored với CRC32 tính theo stream.
    /// Giữ thứ tự, timestamp, external attrs; ghi ZIP64 khi cần. Không giới hạn kích thước.
    /// </summary>
    public static async Task<(long Bytes, int Entries)> RebuildAsync(
        Stream? source,
        IReadOnlyList<ZipRebuildItem> items,
        Stream output,
        IProgress<ArchiveProgress>? progress = null,
        CancellationToken cancellationToken = default,
        bool forceZip64 = false)
    {
        var prepared = new List<Prepared>(items.Count);
        long replacementBytes = 0;
        long totalData = 0;
        foreach (var item in items)
        {
            if (item.ReplacementPath is not null)
            {
                long len = new FileInfo(item.ReplacementPath).Length;
                replacementBytes += len;
                totalData += len;
            }
            else if (item.Original is not null)
            {
                totalData += item.Original.CompressedSize;
            }
            else
            {
                throw new InvalidOperationException($"Mục \"{item.Name}\" không có dữ liệu.");
            }
        }
        long totalWork = replacementBytes + totalData;
        long progressBase = 0;

        foreach (var item in items)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (item.ReplacementPath is not null)
            {
                var file = new FileInfo(item.ReplacementPath);
                uint crc;
                await using (var fs = file.OpenRead())
                {
                    long baseAtStart = progressBase;
                    crc = await Crc32.ComputeAsync(fs,
                        bytes => progress?.Report(new ArchiveProgress(baseAtStart + bytes, totalWork, $"Tính CRC32: {item.Name}")),
                        cancellationToken).ConfigureAwait(false);
                }
                progressBase += file.Length;
                var (time, date) = ToDosDateTime(item.LastModified ?? file.LastWriteTime);
                prepared.Add(new Prepared
                {
                    Item = item,
                    NameBytes = Encoding.UTF8.GetBytes(item.Name),
                    Crc = crc,
                    Size = file.Length,
                    CompressedSize = file.Length,
                    Method = 0,
                    ModTime = time,
                    ModDate = date,
                    ExternalAttrs = item.Name.EndsWith('/')
                        ? (0x41EDu << 16) | 0x10u   // thư mục 040755 + DOS directory
                        : 0x81A4u << 16,            // file 0100644
                    VersionMadeBy = (3 << 8) | 45,
                });
            }
            else
            {
                var o = item.Original!;
                prepared.Add(new Prepared
                {
                    Item = item,
                    NameBytes = Encoding.UTF8.GetBytes(item.Name),
                    Crc = o.Crc,
                    Size = o.Size,
                    CompressedSize = o.CompressedSize,
                    Method = o.Method,
                    ModTime = o.ModTime,
                    ModDate = o.ModDate,
                    ExternalAttrs = o.ExternalAttrs,
                    VersionMadeBy = o.VersionMadeBy,
                    InternalAttrs = o.InternalAttrs,
                    Comment = o.Comment,
                });
            }
        }

        long offset = 0;
        async Task WriteAsync(ReadOnlyMemory<byte> chunk)
        {
            cancellationToken.ThrowIfCancellationRequested();
            await output.WriteAsync(chunk, cancellationToken).ConfigureAwait(false);
            offset += chunk.Length;
        }

        long writtenData = 0;
        foreach (var p in prepared)
        {
            cancellationToken.ThrowIfCancellationRequested();
            p.LocalOffset = offset;
            bool need64 = forceZip64 || p.Size >= U32Max || p.CompressedSize >= U32Max || offset >= U32Max;
            byte[] extra = need64 ? Zip64Extra(p.Size, p.CompressedSize) : Array.Empty<byte>();
            byte[] head = new byte[30];
            BinaryPrimitives.WriteUInt32LittleEndian(head, 0x04034B50);
            BinaryPrimitives.WriteUInt16LittleEndian(head.AsSpan(4), (ushort)(need64 ? 45 : p.Method == 8 ? 20 : 10));
            BinaryPrimitives.WriteUInt16LittleEndian(head.AsSpan(6), 0x0800); // tên UTF-8
            BinaryPrimitives.WriteUInt16LittleEndian(head.AsSpan(8), p.Method);
            BinaryPrimitives.WriteUInt16LittleEndian(head.AsSpan(10), p.ModTime);
            BinaryPrimitives.WriteUInt16LittleEndian(head.AsSpan(12), p.ModDate);
            BinaryPrimitives.WriteUInt32LittleEndian(head.AsSpan(14), p.Crc);
            BinaryPrimitives.WriteUInt32LittleEndian(head.AsSpan(18), need64 ? U32Max : (uint)p.CompressedSize);
            BinaryPrimitives.WriteUInt32LittleEndian(head.AsSpan(22), need64 ? U32Max : (uint)p.Size);
            BinaryPrimitives.WriteUInt16LittleEndian(head.AsSpan(26), (ushort)p.NameBytes.Length);
            BinaryPrimitives.WriteUInt16LittleEndian(head.AsSpan(28), (ushort)extra.Length);
            await WriteAsync(head).ConfigureAwait(false);
            await WriteAsync(p.NameBytes).ConfigureAwait(false);
            if (extra.Length > 0) await WriteAsync(extra).ConfigureAwait(false);

            long writtenBefore = writtenData;
            if (p.Item.ReplacementPath is not null)
            {
                await using var fs = File.OpenRead(p.Item.ReplacementPath);
                await StreamCopy.CopyExactAsync(fs, output, p.Size,
                    copied =>
                    {
                        writtenData = writtenBefore + copied;
                        progress?.Report(new ArchiveProgress(replacementBytes + writtenData, totalWork, $"Ghi: {p.Item.Name}"));
                    },
                    cancellationToken).ConfigureAwait(false);
                offset += p.Size;
                writtenData = writtenBefore + p.Size;
            }
            else
            {
                if (source is null)
                    throw new InvalidOperationException("Thiếu file nguồn để chép entry gốc.");
                long dataOffset = await GetDataOffsetAsync(source, p.Item.Original!, cancellationToken)
                    .ConfigureAwait(false);
                using var raw = new SubStream(source, dataOffset, p.CompressedSize);
                await StreamCopy.CopyExactAsync(raw, output, p.CompressedSize,
                    copied =>
                    {
                        writtenData = writtenBefore + copied;
                        progress?.Report(new ArchiveProgress(replacementBytes + writtenData, totalWork, $"Chép: {p.Item.Name}"));
                    },
                    cancellationToken).ConfigureAwait(false);
                offset += p.CompressedSize;
                writtenData = writtenBefore + p.CompressedSize;
            }
        }

        long centralOffset = offset;
        foreach (var p in prepared)
        {
            byte[] commentBytes = Encoding.UTF8.GetBytes(p.Comment);
            bool need64 = forceZip64 || p.Size >= U32Max || p.CompressedSize >= U32Max || p.LocalOffset >= U32Max;
            byte[] extra = need64 ? Zip64Extra(p.Size, p.CompressedSize, p.LocalOffset) : Array.Empty<byte>();
            byte[] head = new byte[46];
            BinaryPrimitives.WriteUInt32LittleEndian(head, 0x02014B50);
            BinaryPrimitives.WriteUInt16LittleEndian(head.AsSpan(4), p.VersionMadeBy);
            BinaryPrimitives.WriteUInt16LittleEndian(head.AsSpan(6), (ushort)(need64 ? 45 : p.Method == 8 ? 20 : 10));
            BinaryPrimitives.WriteUInt16LittleEndian(head.AsSpan(8), 0x0800);
            BinaryPrimitives.WriteUInt16LittleEndian(head.AsSpan(10), p.Method);
            BinaryPrimitives.WriteUInt16LittleEndian(head.AsSpan(12), p.ModTime);
            BinaryPrimitives.WriteUInt16LittleEndian(head.AsSpan(14), p.ModDate);
            BinaryPrimitives.WriteUInt32LittleEndian(head.AsSpan(16), p.Crc);
            BinaryPrimitives.WriteUInt32LittleEndian(head.AsSpan(20), need64 ? U32Max : (uint)p.CompressedSize);
            BinaryPrimitives.WriteUInt32LittleEndian(head.AsSpan(24), need64 ? U32Max : (uint)p.Size);
            BinaryPrimitives.WriteUInt16LittleEndian(head.AsSpan(28), (ushort)p.NameBytes.Length);
            BinaryPrimitives.WriteUInt16LittleEndian(head.AsSpan(30), (ushort)extra.Length);
            BinaryPrimitives.WriteUInt16LittleEndian(head.AsSpan(32), (ushort)commentBytes.Length);
            BinaryPrimitives.WriteUInt16LittleEndian(head.AsSpan(36), p.InternalAttrs);
            BinaryPrimitives.WriteUInt32LittleEndian(head.AsSpan(38), p.ExternalAttrs);
            BinaryPrimitives.WriteUInt32LittleEndian(head.AsSpan(42), need64 ? U32Max : (uint)p.LocalOffset);
            await WriteAsync(head).ConfigureAwait(false);
            await WriteAsync(p.NameBytes).ConfigureAwait(false);
            if (extra.Length > 0) await WriteAsync(extra).ConfigureAwait(false);
            if (commentBytes.Length > 0) await WriteAsync(commentBytes).ConfigureAwait(false);
        }
        long centralSize = offset - centralOffset;

        bool needEocd64 = forceZip64 || prepared.Count >= 0xFFFF || centralOffset >= U32Max || centralSize >= U32Max;
        if (needEocd64)
        {
            byte[] rec = new byte[56];
            BinaryPrimitives.WriteUInt32LittleEndian(rec, 0x06064B50);
            BinaryPrimitives.WriteUInt64LittleEndian(rec.AsSpan(4), 44);
            BinaryPrimitives.WriteUInt16LittleEndian(rec.AsSpan(12), (3 << 8) | 45);
            BinaryPrimitives.WriteUInt16LittleEndian(rec.AsSpan(14), 45);
            BinaryPrimitives.WriteUInt64LittleEndian(rec.AsSpan(24), (ulong)prepared.Count);
            BinaryPrimitives.WriteUInt64LittleEndian(rec.AsSpan(32), (ulong)prepared.Count);
            BinaryPrimitives.WriteUInt64LittleEndian(rec.AsSpan(40), (ulong)centralSize);
            BinaryPrimitives.WriteUInt64LittleEndian(rec.AsSpan(48), (ulong)centralOffset);
            long recOffset = offset;
            await WriteAsync(rec).ConfigureAwait(false);
            byte[] loc = new byte[20];
            BinaryPrimitives.WriteUInt32LittleEndian(loc, 0x07064B50);
            BinaryPrimitives.WriteUInt64LittleEndian(loc.AsSpan(8), (ulong)recOffset);
            BinaryPrimitives.WriteUInt32LittleEndian(loc.AsSpan(16), 1);
            await WriteAsync(loc).ConfigureAwait(false);
        }

        byte[] eocd = new byte[22];
        BinaryPrimitives.WriteUInt32LittleEndian(eocd, 0x06054B50);
        BinaryPrimitives.WriteUInt16LittleEndian(eocd.AsSpan(8), (ushort)(needEocd64 ? 0xFFFF : prepared.Count));
        BinaryPrimitives.WriteUInt16LittleEndian(eocd.AsSpan(10), (ushort)(needEocd64 ? 0xFFFF : prepared.Count));
        BinaryPrimitives.WriteUInt32LittleEndian(eocd.AsSpan(12), needEocd64 ? U32Max : (uint)centralSize);
        BinaryPrimitives.WriteUInt32LittleEndian(eocd.AsSpan(16), needEocd64 ? U32Max : (uint)centralOffset);
        await WriteAsync(eocd).ConfigureAwait(false);
        await output.FlushAsync(cancellationToken).ConfigureAwait(false);
        progress?.Report(new ArchiveProgress(totalWork, totalWork, "Hoàn tất"));
        return (offset, prepared.Count);
    }
}
