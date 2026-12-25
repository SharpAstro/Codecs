using SharpAstro.Jbig2;

namespace SharpAstro.Codecs.Tests;

/// <summary>
/// Writes the large JBIG2 pages the <c>--jbig2-report</c> benchmark times (Codecs #143): one generated line drawing at
/// the size of an A0 sheet at 400 dpi, coded six ways. Opt-in: it runs only when <c>JBIG2_LARGE_DIR</c> names a folder
/// (and takes minutes), and the files it writes stay out of the repository.
/// <para>
/// Every file is decoded again and compared with the page it was built from, so a benchmark input that codes something
/// other than it claims cannot be timed by mistake.
/// </para>
/// </summary>
public sealed class Jbig2LargePageInputs(ITestOutputHelper output)
{
    private const int Width = 13_244, Height = 18_724;

    [Fact]
    public void WriteLargePages()
    {
        var folder = Environment.GetEnvironmentVariable("JBIG2_LARGE_DIR");
        Assert.SkipUnless(!string.IsNullOrWhiteSpace(folder), "JBIG2_LARGE_DIR does not name a folder for the large pages.");
        Directory.CreateDirectory(folder!);

        var drawing = Drawing();
        Write(folder!, "large-generic", drawing,
            Page(Segment(1, SegmentType.ImmediateGenericRegion, Jbig2StreamBuilder.GenericRegionSegment(drawing))));
        Write(folder!, "large-generic-tpgdon", drawing,
            Page(Segment(1, SegmentType.ImmediateGenericRegion,
                Jbig2StreamBuilder.GenericRegionSegment(drawing, typicalPrediction: true))));
        Write(folder!, "large-mmr", drawing,
            Page(Segment(1, SegmentType.ImmediateGenericRegion,
                Jbig2StreamBuilder.MmrGenericRegionSegment(Width, Height, Group4Tiff.Encode(drawing.Data, Width, Height).Coded))));
        WriteSymbolPage(folder!, drawing);
        WriteRefinedPage(folder!, drawing);
        WriteHalftonePage(folder!, drawing);
    }

    /// <summary>A dictionary holding the drawing as one page-sized symbol and some small glyphs, placed by a text region.</summary>
    private void WriteSymbolPage(string folder, Jbig2Bitmap drawing)
    {
        var glyphs = new List<Jbig2Bitmap>();
        for (var i = 0; i < 8; i++) glyphs.Add(Glyph(i, 24, 32));

        var symbols = glyphs.Append(drawing).ToArray();
        var placements = new List<Jbig2SymbolBuilder.Placement> { new(glyphs.Count, 0, 0) };
        for (var row = 0; row < 40; row++)
            for (var column = 0; column < 80; column++)
                placements.Add(new((row + column) % glyphs.Count, 200 + column * 150, 300 + row * 450));

        var expected = new Jbig2Bitmap(Width, Height);
        foreach (var placement in placements)
            expected.Combine(symbols[placement.Id], placement.S, placement.T, CombinationOperator.Or);

        Write(folder, "large-symbol", expected, Page(
            Segment(1, SegmentType.SymbolDictionary, Jbig2SymbolBuilder.SymbolDictionarySegment(symbols)),
            Jbig2StreamBuilder.Segment(2, SegmentType.ImmediateTextRegion, 1,
                Jbig2SymbolBuilder.TextRegionSegment(Width, Height, symbols, [.. placements]), referredTo: [1])));
    }

    /// <summary>A generic region of the drawing, then a refinement of the whole page that changes parts of it.</summary>
    private void WriteRefinedPage(string folder, Jbig2Bitmap drawing)
    {
        var refined = new Jbig2Bitmap(Width, Height);
        drawing.Data.CopyTo(refined.Data, 0);
        for (var k = 0; k < 60; k++)
            Fill(refined, 100 + k * 211 % (Width - 400), 100 + k * 307 % (Height - 400), 200, 120, (byte)(k % 2));

        Write(folder, "large-refinement", refined, Page(
            Segment(1, SegmentType.ImmediateGenericRegion, Jbig2StreamBuilder.GenericRegionSegment(drawing)),
            Segment(2, SegmentType.ImmediateRefinementRegion,
                Jbig2StreamBuilder.RefinementRegionSegment(refined, drawing, op: CombinationOperator.Replace))));
    }

    /// <summary>The drawing as a halftone: each 8x8 cell's darkness picks one of 16 dither patterns.</summary>
    private void WriteHalftonePage(string folder, Jbig2Bitmap drawing)
    {
        const int cell = 8, levels = 16;
        var gridWidth = (Width + cell - 1) / cell;
        var gridHeight = (Height + cell - 1) / cell;
        var grey = new int[gridWidth * gridHeight];
        for (var y = 0; y < Height; y++)
            for (var x = 0; x < Width; x++)
                grey[y / cell * gridWidth + x / cell] += drawing.Data[y * Width + x];
        for (var i = 0; i < grey.Length; i++) grey[i] = Math.Min(levels - 1, (grey[i] * (levels - 1) + 63) / 64);

        var patterns = Jbig2HalftoneTests.Patterns(levels, cell, cell);
        var expected = new Jbig2Bitmap(Width, Height);
        for (var m = 0; m < gridHeight; m++)
            for (var n = 0; n < gridWidth; n++)
                expected.Combine(patterns[grey[m * gridWidth + n]], n * cell, m * cell, CombinationOperator.Or);

        Write(folder, "large-halftone", expected, Page(
            Segment(1, SegmentType.PatternDictionary, Jbig2HalftoneTests.PatternDictionarySegment(patterns)),
            Jbig2StreamBuilder.Segment(2, SegmentType.ImmediateHalftoneRegion, 1,
                Jbig2HalftoneTests.HalftoneRegionSegment(Width, Height, grey, gridWidth, gridHeight, levels, patterns),
                referredTo: [1])));
    }

    private static byte[] Segment(uint number, SegmentType type, byte[] data) =>
        Jbig2StreamBuilder.Segment(number, type, 1, data);

    private static byte[] Page(params byte[][] segments) => Jbig2StreamBuilder.SequentialFile(
        [Segment(0, SegmentType.PageInformation,
            Jbig2StreamBuilder.PageInformation(Width, Height, allowOperatorOverride: true)), .. segments]);

    private void Write(string folder, string name, Jbig2Bitmap expected, byte[] file)
    {
        var path = Path.Combine(folder, name + ".jb2");
        File.WriteAllBytes(path, file);
        var page = Jbig2Decoder.DecodeFile(file);
        Assert.Equal(expected.Width, page.Width);
        Assert.Equal(expected.Height, page.Height);
        Assert.True(page.Bits.SequenceEqual(expected.Data), $"{name} does not decode to the page it was built from.");
        output.WriteLine($"{path}: {file.Length:N0} bytes");
    }

    // ---- the drawing -------------------------------------------------------------

    /// <summary>A border, a grid of rules, rectangles with hatching, diagonals, circles and rows of marks.</summary>
    private static Jbig2Bitmap Drawing()
    {
        var page = new Jbig2Bitmap(Width, Height);
        var random = new Random(143);

        Box(page, 80, 80, Width - 160, Height - 160, 12);
        for (var x = 640; x < Width - 80; x += 1_270) Fill(page, x, 80, 3, Height - 160, 1);
        for (var y = 900; y < Height - 80; y += 1_410) Fill(page, 80, y, Width - 160, 3, 1);

        for (var k = 0; k < 260; k++)
        {
            var w = random.Next(120, 1_100);
            var h = random.Next(80, 700);
            var x = random.Next(100, Width - w - 100);
            var y = random.Next(100, Height - h - 100);
            Box(page, x, y, w, h, random.Next(2, 6));
            if (k % 5 != 0) continue;

            for (var d = -h; d < w; d += 24)
                Line(page, x + Math.Max(d, 0), y + Math.Max(-d, 0), x + Math.Min(d + h, w), y + Math.Min(w - d, h));
        }

        for (var k = 0; k < 150; k++)
            Line(page, random.Next(Width), random.Next(Height), random.Next(Width), random.Next(Height));

        for (var k = 0; k < 90; k++)
        {
            var radius = random.Next(40, 420);
            var cx = random.Next(radius, Width - radius);
            var cy = random.Next(radius, Height - radius);
            for (var i = 0; i < radius * 8; i++)
            {
                var angle = i * Math.PI / (radius * 4);
                Fill(page, cx + (int)(radius * Math.Cos(angle)), cy + (int)(radius * Math.Sin(angle)), 2, 2, 1);
            }
        }

        // Rows of short marks, standing for lettering.
        for (var y = 400; y < Height - 400; y += 1_100)
            for (var x = 200; x < Width - 200; x += random.Next(14, 40))
                Fill(page, x, y + random.Next(6), random.Next(3, 11), random.Next(8, 34), 1);

        return page;
    }

    private static Jbig2Bitmap Glyph(int seed, int width, int height)
    {
        var glyph = new Jbig2Bitmap(width, height);
        var random = new Random(seed);
        for (var k = 0; k < 6; k++)
            Fill(glyph, random.Next(width - 4), random.Next(height - 4), random.Next(3, width / 2), random.Next(3, 10), 1);
        return glyph;
    }

    private static void Box(Jbig2Bitmap page, int x, int y, int width, int height, int thickness)
    {
        Fill(page, x, y, width, thickness, 1);
        Fill(page, x, y + height - thickness, width, thickness, 1);
        Fill(page, x, y, thickness, height, 1);
        Fill(page, x + width - thickness, y, thickness, height, 1);
    }

    private static void Fill(Jbig2Bitmap page, int x, int y, int width, int height, byte value)
    {
        var x0 = Math.Max(x, 0);
        var x1 = Math.Min(x + width, page.Width);
        if (x1 <= x0) return;

        for (var row = Math.Max(y, 0); row < Math.Min(y + height, page.Height); row++)
            page.Data.AsSpan(row * page.Width + x0, x1 - x0).Fill(value);
    }

    private static void Line(Jbig2Bitmap page, int x0, int y0, int x1, int y1)
    {
        var steps = Math.Max(Math.Abs(x1 - x0), Math.Abs(y1 - y0));
        for (var i = 0; i <= steps; i++)
        {
            var x = x0 + (int)((long)(x1 - x0) * i / Math.Max(steps, 1));
            var y = y0 + (int)((long)(y1 - y0) * i / Math.Max(steps, 1));
            Fill(page, x, y, 2, 2, 1);
        }
    }
}
