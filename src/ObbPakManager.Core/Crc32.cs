namespace ObbPakManager.Core;

/// <summary>CRC-32 (IEEE, đa thức 0xEDB88320) tính theo stream.</summary>
public sealed class Crc32
{
    private static readonly uint[] Table = BuildTable();
    private uint _crc = 0xFFFF_FFFF;

    private static uint[] BuildTable()
    {
        var table = new uint[256];
        for (uint n = 0; n < 256; n++)
        {
            uint c = n;
            for (int k = 0; k < 8; k++)
                c = (c & 1) != 0 ? 0xEDB88320u ^ (c >> 1) : c >> 1;
            table[n] = c;
        }
        return table;
    }

    public void Update(ReadOnlySpan<byte> data)
    {
        uint c = _crc;
        foreach (byte b in data)
            c = Table[(c ^ b) & 0xFF] ^ (c >> 8);
        _crc = c;
    }

    public uint Value => _crc ^ 0xFFFF_FFFF;

    public static uint Compute(ReadOnlySpan<byte> data)
    {
        var crc = new Crc32();
        crc.Update(data);
        return crc.Value;
    }

    public static async Task<uint> ComputeAsync(
        Stream stream,
        Action<long>? onBytes = null,
        CancellationToken cancellationToken = default)
    {
        var crc = new Crc32();
        byte[] buffer = new byte[1024 * 1024];
        long total = 0;
        int read;
        while ((read = await stream.ReadAsync(buffer, cancellationToken).ConfigureAwait(false)) > 0)
        {
            crc.Update(buffer.AsSpan(0, read));
            total += read;
            onBytes?.Invoke(total);
        }
        return crc.Value;
    }
}
