using SharpAstro.Jbig2;
using Shouldly;

namespace SharpAstro.Codecs.Tests;

/// <summary>
/// The 448-byte JBIG2 /SMask of an Internet Archive scan (Codecs #115): a symbol dictionary and a text
/// region over a ONE-symbol dictionary, whose symbol IDs are zero bits wide (reading one bit desynchronised
/// the region and failed with "more symbol instances than declared"). This is the witness for that ID width,
/// not for the overrun tolerance (the mask places exactly its 2 declared instances; synthetic streams in
/// Jbig2TextRegionTests cover that). Embedded stream, no globals, /Decode [1 0] is the PDF layer's, so the
/// bits here are T.88's (1 = black).
/// </summary>
public sealed class Jbig2ScanMaskFixtureTests(ITestOutputHelper output)
{
    private const string Name = "ia-addresssettingfo01miss-p12-smask";
    private const int Width = 2461, Height = 4042;

    [Fact]
    public void TheScanMask_DecodesToJbig2decsRaster()
    {
        var stream = File.ReadAllBytes(Path.Combine(Jbig2SymbolFixtureTests.FixtureDirectory, Name + ".jb2"));
        stream.Length.ShouldBe(448);
        var expected = ReadPbm(Path.Combine(Jbig2SymbolFixtureTests.FixtureDirectory, Name + ".pbm"));
        expected.Width.ShouldBe(Width);
        expected.Height.ShouldBe(Height);

        var image = Jbig2Decoder.Decode(stream, ReadOnlySpan<byte>.Empty, Width, Height);
        image.Width.ShouldBe(Width);
        image.Height.ShouldBe(Height);
        output.WriteLine($"{stream.Length} bytes -> {image.Width}x{image.Height}");

        Same(image.Bits, expected.Bits, "committed PBM");
    }

    [Fact]
    public void TheScanMask_AgreesWithLiveJbig2dec()
    {
        Jbig2Oracle.RequireOrSkip();
        var stream = File.ReadAllBytes(Path.Combine(Jbig2SymbolFixtureTests.FixtureDirectory, Name + ".jb2"));
        var live = Jbig2Oracle.Decode(stream, embedded: true);
        live.Width.ShouldBe(Width);
        live.Height.ShouldBe(Height);

        var image = Jbig2Decoder.Decode(stream, ReadOnlySpan<byte>.Empty, Width, Height);
        Same(image.Bits, live.Bits, "live jbig2dec");
    }

    private static void Same(ReadOnlySpan<byte> actual, byte[] expected, string what)
    {
        actual.Length.ShouldBe(expected.Length);
        if (actual.SequenceEqual(expected)) return;
        var first = 0;
        while (actual[first] == expected[first]) first++;
        var list = new System.Text.StringBuilder();
        int count = 0, minX = Width, maxX = 0, minY = Height, maxY = 0, oursOnly = 0;
        for (var i = 0; i < expected.Length; i++)
        {
            if (actual[i] == expected[i]) continue;
            count++;
            if (count <= 16) list.Append($" ({i % Width},{i / Width}:{(actual[i] == 1 ? 'O' : 'J')})");
            if (actual[i] == 1) oursOnly++;
            minX = Math.Min(minX, i % Width); maxX = Math.Max(maxX, i % Width);
            minY = Math.Min(minY, i / Width); maxY = Math.Max(maxY, i / Width);
        }

        throw new ShouldAssertException(
            $"{what}: first difference at ({first % Width},{first / Width}); {count} pixels differ " +
            $"({oursOnly} black only in ours) within x {minX}-{maxX}, y {minY}-{maxY}:{list}");
    }

    /// <summary>Reads a binary PBM (P4) into one byte per pixel, 1 = black.</summary>
    internal static (int Width, int Height, byte[] Bits) ReadPbm(string path)
    {
        var data = File.ReadAllBytes(path);
        var position = 0;

        string Token()
        {
            while (position < data.Length && char.IsWhiteSpace((char)data[position])) position++;
            var start = position;
            while (position < data.Length && !char.IsWhiteSpace((char)data[position])) position++;
            return System.Text.Encoding.ASCII.GetString(data, start, position - start);
        }

        Token().ShouldBe("P4");
        var width = int.Parse(Token());
        var height = int.Parse(Token());
        position++;

        var stride = (width + 7) / 8;
        var bits = new byte[width * height];
        for (var y = 0; y < height; y++)
            for (var x = 0; x < width; x++)
                bits[y * width + x] = (byte)((data[position + y * stride + (x >> 3)] >> (7 - (x & 7))) & 1);
        return (width, height, bits);
    }
}
