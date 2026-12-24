using System.Buffers.Binary;
using System.IO.Compression;

namespace SharpAstro.Codecs.Tests;

/// <summary>
/// Hand-built PNG files with a chosen filter on every row, zlib stream and chunk layout, for tests of the
/// row-by-row readers.
/// </summary>
internal static class PngRowBuilder
{
    /// <summary>Every row filtered with <paramref name="filterType"/>, each prefixed with it (PNG §9.2).</summary>
    internal static byte[] Filtered(byte[] samples, int rowBytes, int h, int bpp, byte filterType) =>
        Filtered(samples, rowBytes, h, bpp, _ => filterType);

    /// <summary>Row <c>y</c> filtered with <c>filterOfRow(y)</c>, each prefixed with it (PNG §9.2).</summary>
    internal static byte[] Filtered(byte[] samples, int rowBytes, int h, int bpp, Func<int, byte> filterOfRow)
    {
        var raw = new byte[(rowBytes + 1) * h];
        for (var y = 0; y < h; y++)
        {
            var filterType = filterOfRow(y);
            raw[y * (rowBytes + 1)] = filterType;
            for (var i = 0; i < rowBytes; i++)
            {
                int x = samples[y * rowBytes + i];
                var a = i >= bpp ? samples[y * rowBytes + i - bpp] : 0;
                var b = y > 0 ? samples[(y - 1) * rowBytes + i] : 0;
                var c = i >= bpp && y > 0 ? samples[(y - 1) * rowBytes + i - bpp] : 0;
                var predicted = filterType switch
                {
                    1 => a,
                    2 => b,
                    3 => (a + b) / 2,
                    4 => Paeth(a, b, c),
                    _ => 0,
                };
                raw[y * (rowBytes + 1) + 1 + i] = (byte)(x - predicted);
            }
        }
        return raw;
    }

    internal static int Paeth(int a, int b, int c)
    {
        var p = a + b - c;
        int pa = Math.Abs(p - a), pb = Math.Abs(p - b), pc = Math.Abs(p - c);
        if (pa <= pb && pa <= pc) return a;
        return pb <= pc ? b : c;
    }

    /// <summary>A PNG of the filtered rows <paramref name="raw"/>, its zlib stream cut into IDATs of
    /// <paramref name="idatBytes"/> bytes.</summary>
    internal static byte[] PngFile(int w, int h, int colorType, int bitDepth, byte[] raw, int idatBytes = int.MaxValue,
        byte interlace = 0)
    {
        using var ms = new MemoryStream();
        ms.Write([0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A]);
        var ihdr = new byte[13];
        BinaryPrimitives.WriteUInt32BigEndian(ihdr.AsSpan(0, 4), (uint)w);
        BinaryPrimitives.WriteUInt32BigEndian(ihdr.AsSpan(4, 4), (uint)h);
        ihdr[8] = (byte)bitDepth;
        ihdr[9] = (byte)colorType;
        ihdr[12] = interlace;
        WriteChunk(ms, "IHDR"u8, ihdr);

        byte[] compressed;
        using (var z = new MemoryStream())
        {
            using (var zs = new ZLibStream(z, CompressionLevel.Optimal, leaveOpen: true))
                zs.Write(raw);
            compressed = z.ToArray();
        }
        for (var o = 0; o < compressed.Length; o += idatBytes)
            WriteChunk(ms, "IDAT"u8, compressed.AsSpan(o, Math.Min(idatBytes, compressed.Length - o)));
        WriteChunk(ms, "IEND"u8, []);
        return ms.ToArray();
    }

    internal static void WriteChunk(Stream s, ReadOnlySpan<byte> type, ReadOnlySpan<byte> data)
    {
        Span<byte> word = stackalloc byte[4];
        BinaryPrimitives.WriteUInt32BigEndian(word, (uint)data.Length);
        s.Write(word);
        s.Write(type);
        s.Write(data);
        var c = 0xFFFFFFFFu;
        foreach (var x in type) c = Crc[(c ^ x) & 0xFF] ^ (c >> 8);
        foreach (var x in data) c = Crc[(c ^ x) & 0xFF] ^ (c >> 8);
        BinaryPrimitives.WriteUInt32BigEndian(word, c ^ 0xFFFFFFFFu);
        s.Write(word);
    }

    private static readonly uint[] Crc = Enumerable.Range(0, 256).Select(n =>
    {
        var c = (uint)n;
        for (var k = 0; k < 8; k++) c = (c & 1) != 0 ? 0xEDB88320u ^ (c >> 1) : c >> 1;
        return c;
    }).ToArray();
}
