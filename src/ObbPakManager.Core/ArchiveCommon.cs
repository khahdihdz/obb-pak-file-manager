namespace ObbPakManager.Core;

/// <summary>Tiến trình xử lý theo byte, kèm nhãn hiển thị.</summary>
public sealed record ArchiveProgress(long Done, long Total, string Label);

public enum ArchiveKind
{
    Unknown,
    Zip,
    Pak,
}

/// <summary>
/// Stream con chỉ-đọc trên một vùng [offset, offset+length) của stream cha.
/// Dùng để mở .pak lồng trong OBB mà không trích xuất toàn bộ file.
/// </summary>
public sealed class SubStream : Stream
{
    private readonly Stream _base;
    private readonly long _offset;
    private readonly long _length;
    private readonly bool _leaveOpen;
    private long _position;

    public SubStream(Stream baseStream, long offset, long length, bool leaveOpen = true)
    {
        ArgumentNullException.ThrowIfNull(baseStream);
        if (!baseStream.CanSeek)
            throw new ArgumentException("Stream cha phải seek được.", nameof(baseStream));
        if (offset < 0 || length < 0 || offset + length > baseStream.Length)
            throw new ArgumentOutOfRangeException(nameof(offset), "Vùng con vượt quá stream cha.");
        _base = baseStream;
        _offset = offset;
        _length = length;
        _leaveOpen = leaveOpen;
    }

    public override bool CanRead => true;
    public override bool CanSeek => true;
    public override bool CanWrite => false;
    public override long Length => _length;

    public override long Position
    {
        get => _position;
        set => Seek(value, SeekOrigin.Begin);
    }

    public override long Seek(long offset, SeekOrigin origin)
    {
        long target = origin switch
        {
            SeekOrigin.Begin => offset,
            SeekOrigin.Current => _position + offset,
            SeekOrigin.End => _length + offset,
            _ => throw new ArgumentOutOfRangeException(nameof(origin)),
        };
        if (target < 0 || target > _length)
            throw new IOException("Seek vượt quá vùng con.");
        _position = target;
        return _position;
    }

    public override int Read(byte[] buffer, int offset, int count)
    {
        int toRead = (int)Math.Min(count, _length - _position);
        if (toRead <= 0) return 0;
        lock (_base)
        {
            _base.Seek(_offset + _position, SeekOrigin.Begin);
            int read = _base.Read(buffer, offset, toRead);
            _position += read;
            return read;
        }
    }

    public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        int toRead = (int)Math.Min(buffer.Length, _length - _position);
        if (toRead <= 0) return ValueTask.FromResult(0);
        // Stream cha dùng chung với session cha nên đọc đồng bộ dưới lock để tránh seek chồng nhau.
        lock (_base)
        {
            _base.Seek(_offset + _position, SeekOrigin.Begin);
            int read = _base.Read(buffer.Span[..toRead]);
            _position += read;
            return ValueTask.FromResult(read);
        }
    }

    public override void Flush() { }
    public override void SetLength(long value) => throw new NotSupportedException();
    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

    protected override void Dispose(bool disposing)
    {
        if (disposing && !_leaveOpen)
            _base.Dispose();
        base.Dispose(disposing);
    }
}

internal static class StreamCopy
{
    public const int BufferSize = 4 * 1024 * 1024;

    /// <summary>Chép đúng <paramref name="length"/> byte từ vị trí hiện tại của source sang destination.</summary>
    public static async Task CopyExactAsync(
        Stream source, Stream destination, long length,
        Action<long>? onCopied = null, CancellationToken cancellationToken = default)
    {
        byte[] buffer = new byte[BufferSize];
        long remaining = length;
        long copied = 0;
        while (remaining > 0)
        {
            cancellationToken.ThrowIfCancellationRequested();
            int toRead = (int)Math.Min(buffer.Length, remaining);
            int read = await source.ReadAsync(buffer.AsMemory(0, toRead), cancellationToken).ConfigureAwait(false);
            if (read == 0)
                throw new EndOfStreamException("File bị cắt cụt khi đang đọc dữ liệu.");
            await destination.WriteAsync(buffer.AsMemory(0, read), cancellationToken).ConfigureAwait(false);
            remaining -= read;
            copied += read;
            onCopied?.Invoke(copied);
        }
    }

    /// <summary>Chép tối đa <paramref name="maxBytes"/> byte (dùng cho xem trước), trả số byte đã chép.</summary>
    public static async Task<long> CopyUpToAsync(
        Stream source, Stream destination, long maxBytes, CancellationToken cancellationToken = default)
    {
        byte[] buffer = new byte[256 * 1024];
        long copied = 0;
        while (copied < maxBytes)
        {
            cancellationToken.ThrowIfCancellationRequested();
            int toRead = (int)Math.Min(buffer.Length, maxBytes - copied);
            int read = await source.ReadAsync(buffer.AsMemory(0, toRead), cancellationToken).ConfigureAwait(false);
            if (read == 0) break;
            await destination.WriteAsync(buffer.AsMemory(0, read), cancellationToken).ConfigureAwait(false);
            copied += read;
        }
        return copied;
    }

    public static async Task<byte[]> ReadExactAtAsync(
        Stream stream, long offset, int length, CancellationToken cancellationToken = default)
    {
        if (offset < 0 || length < 0 || offset + length > stream.Length)
            throw new InvalidDataException("Vùng đọc vượt quá kích thước file.");
        byte[] buffer = new byte[length];
        stream.Seek(offset, SeekOrigin.Begin);
        await stream.ReadExactlyAsync(buffer, cancellationToken).ConfigureAwait(false);
        return buffer;
    }
}
