using System.Buffers.Binary;
using SharpAstro.Jpeg2000;
using Shouldly;

namespace SharpAstro.Codecs.Tests;

/// <summary>
/// Tiles and tile-parts as the headers say them (T.800 A.4 to A.6, B.3): each tile's rectangle, its parts and the
/// styles that hold for it, and every way a codestream can say them wrong. Nothing of more than one tile decodes yet,
/// which is pinned here too. The fixtures in <c>jpeg2000-tiles</c> and <c>jpeg2000-tiles-lossy</c> are written and
/// verified by <c>Oracle/jpeg2000/make-fixtures.sh</c>; the refusals and the precedence rules are synthesised, since
/// no encoder writes them.
/// </summary>
public class Jpeg2000TileHeaderTests
{
    private static byte[] Fixture(string name, string folder = "jpeg2000-tiles") =>
        File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "Fixtures", folder, name));

    [Theory]
    [InlineData("tiles-gray37x23.j2k", "0,0,16,16 16,0,32,16 32,0,37,16 0,16,16,23 16,16,32,23 32,16,37,23")]
    // Image origin (3,5), grid origin (1,2), tiles of 11 by 7.
    [InlineData("tiles-origin33x21.j2k",
        "3,5,12,9 12,5,23,9 23,5,34,9 34,5,36,9 3,9,12,16 12,9,23,16 23,9,34,16 34,9,36,16 " +
        "3,16,12,23 12,16,23,23 23,16,34,23 34,16,36,23 3,23,12,26 12,23,23,26 23,23,34,26 34,23,36,26")]
    // The last tile is one sample wide, at x = 11.
    [InlineData("tiles-lone12x16.j2k", "0,0,11,8 11,0,12,8 0,8,11,16 11,8,12,16")]
    public void Tiles_CoverTheImageInRasterOrder(string file, string rectangles)
    {
        var header = CodestreamReader.Read(Fixture(file));

        string.Join(' ', header.Tiles.Select(t => $"{t.Bounds.X0},{t.Bounds.Y0},{t.Bounds.X1},{t.Bounds.Y1}"))
            .ShouldBe(rectangles);
        header.Tiles.Select(t => t.Index).ShouldBe(Enumerable.Range(0, header.Tiles.Length));
    }

    [Fact]
    public void InterleavedTileParts_AreGroupedByTileInOrder()
    {
        var interleaved = CodestreamReader.Read(Fixture("tiles-interleaved.j2k"));
        var straight = CodestreamReader.Read(Fixture("tiles-tpr37x23.j2k"));

        // The file holds tile-part 0 of every tile, then tile-part 1 of every tile, and so on.
        var tiles = straight.Tiles.Length;
        tiles.ShouldBe(6);
        var perTile = straight.Tiles[0].Parts.Length;
        perTile.ShouldBeGreaterThan(1);
        interleaved.TileParts.Select(p => (p.PartIndex, p.TileIndex))
            .ShouldBe(Enumerable.Range(0, perTile).SelectMany(p => Enumerable.Range(0, tiles).Select(t => (p, t))));

        var bytes = Fixture("tiles-interleaved.j2k");
        var straightBytes = Fixture("tiles-tpr37x23.j2k");
        for (var t = 0; t < tiles; t++)
        {
            var parts = interleaved.Tiles[t].Parts;
            parts.Select(p => p.TileIndex).ShouldAllBe(i => i == t);
            parts.Select(p => p.PartIndex).ShouldBe(Enumerable.Range(0, perTile));
            for (var i = 0; i < perTile; i++)
                bytes.AsSpan(parts[i].Start, parts[i].Length).ToArray()
                    .ShouldBe(straightBytes.AsSpan(straight.Tiles[t].Parts[i].Start, straight.Tiles[t].Parts[i].Length).ToArray());
        }
    }

    [Fact]
    public void ATilesOwnCodAndQcd_HoldForThatTileOnly()
    {
        var header = CodestreamReader.Read(Fixture("tiles-own-cod.j2k"));

        var own = header.Tiles[1];
        own.ComponentCoding[0].DecompositionLevels.ShouldBe(1);
        own.ComponentCoding[0].CodeBlockWidthExponent.ShouldBe(3);
        own.ComponentQuantization[0].Exponents.Length.ShouldBe(4);
        own.Layers.ShouldBe(2);

        foreach (var tile in header.Tiles.Where(t => t.Index != 1))
        {
            tile.ComponentCoding.ShouldBeSameAs(header.ComponentCoding);
            tile.ComponentQuantization.ShouldBeSameAs(header.ComponentQuantization);
            tile.ComponentCoding[0].DecompositionLevels.ShouldBe(2);
            tile.Layers.ShouldBe(1);
        }

        header.MinimumDecompositionLevels.ShouldBe(1);
    }

    [Fact]
    public void ATilesCocAndQcc_WinOverItsCodAndQcd()
    {
        var header = CodestreamReader.Read(Fixture("tiles-own-coc-qcc.j2k"));

        // The tile's COD says two levels, as the main header's does; its COC for each component says one.
        var own = header.Tiles[1];
        own.ComponentCoding.Select(c => c.DecompositionLevels).ShouldBe([1, 1, 1]);
        own.ComponentQuantization.Select(q => q.Exponents.Length).ShouldBe([4, 4, 4]);
        header.Tiles[0].ComponentCoding.Select(c => c.DecompositionLevels).ShouldBe([2, 2, 2]);
    }

    [Fact]
    public void TheComponentTransform_IsTheTilesOwn()
    {
        var header = CodestreamReader.Read(Fixture("tiles-mct-mix.j2k"));

        header.MultipleComponentTransform.ShouldBeTrue();
        header.Tiles.Select(t => t.MultipleComponentTransform).ShouldBe([true, false, true, true, true, true]);
    }

    [Fact]
    public void AWavelet_CanDifferFromTileToTile()
    {
        var header = CodestreamReader.Read(Fixture("tiles97-among-53.j2k", "jpeg2000-tiles-lossy"));

        header.Tiles[1].ComponentCoding[0].Transform.ShouldBe(WaveletTransform.Irreversible97);
        header.Tiles[0].ComponentCoding[0].Transform.ShouldBe(WaveletTransform.Reversible53);
    }

    [Theory]
    [MemberData(nameof(TiledFiles))]
    public void EveryTiledFixture_Reads(string folder, string name)
    {
        var header = CodestreamReader.Read(Codestream(Fixture(name, folder)));

        header.Tiles.Length.ShouldBe((int)header.Siz.TileCount);
        header.Tiles.Sum(t => t.Parts.Length).ShouldBe(header.TileParts.Count);
        foreach (var tile in header.Tiles)
        {
            tile.Bounds.IsEmpty.ShouldBeFalse();
            tile.Parts.ShouldNotBeEmpty();
        }
    }

    public static TheoryData<string, string> TiledFiles()
    {
        var data = new TheoryData<string, string>();
        foreach (var (folder, name) in Jpeg2000FixtureFiles.In("jpeg2000-tiles", "jpeg2000-tiles-lossy")) data.Add(folder, name);
        return data;
    }

    private static byte[] Codestream(byte[] file)
    {
        if (!Jpeg2000Decoder.IsJp2(file)) return file;
        var layout = Jp2Reader.Read(file);
        return file.AsSpan(layout.CodestreamStart, layout.CodestreamLength).ToArray();
    }

    /// <summary>A single tile with its own styles in its tile-part header decodes, by those styles.</summary>
    [Fact]
    public void ASingleTileWithItsOwnStyles_Decodes()
    {
        var image = Jpeg2000Decoder.Decode(Fixture("tiles-single-own-cod.j2k"));

        image.Samples.ShouldEqualSamples(
            Pnm.Read(Path.Combine(AppContext.BaseDirectory, "Fixtures", "jpeg2000-tiles", "tiles-single-own-cod.pgm")).Samples);
    }

    /// <summary>More than one tile or tile-part is read and not decoded: nothing may say it would.</summary>
    [Theory]
    [InlineData("tiles-gray37x23.j2k")]
    [InlineData("tiles-rgb37x23.j2k")]
    [InlineData("tiles-planar4.j2k")]
    [InlineData("tiles-tpr37x23.j2k")]
    [InlineData("tiles-jp2-rgb.jp2")]
    public void ATiledImage_IsRefusedEverywhere(string name)
    {
        var bytes = Fixture(name);

        Should.Throw<NotSupportedException>(() => Jpeg2000Decoder.ReadInfo(bytes));
        Should.Throw<NotSupportedException>(() => Jpeg2000Decoder.Decode(bytes));
        Should.Throw<NotSupportedException>(() => Jpeg2000Decoder.DecodeRgba8(bytes, 0));
        Should.Throw<NotSupportedException>(() => Jpeg2000Decoder.DecodeGray8(bytes, 0));
        Should.Throw<NotSupportedException>(() => Jpeg2000Decoder.DecodeCmyk8(bytes, 0));
        Should.Throw<NotSupportedException>(() => Jpeg2000RowReader.Open(bytes));
        Jpeg2000ImageDecoder.TryReadInfo(bytes, out _).ShouldBeFalse();
        Jpeg2000ImageDecoder.TryDecode(bytes, out _).ShouldBeFalse();
    }

    /// <summary>One tile in two parts is refused as well as two tiles of one part.</summary>
    [Fact]
    public void OneTileInTwoParts_IsRefused()
    {
        var bytes = new Synthetic(tiles: 1).Part(0, 0).Part(0, 1).Build();

        CodestreamReader.Read(bytes).Tiles[0].Parts.Length.ShouldBe(2);
        Should.Throw<NotSupportedException>(() => Jpeg2000Decoder.ReadInfo(bytes)).Message.ShouldContain("tile-parts");
    }

    /// <summary>
    /// A.6: the tile's COC, then the tile's COD, then the main COC, then the main COD, and the same for QCC and QCD.
    /// Told apart by decomposition levels and by guard bits.
    /// </summary>
    [Fact]
    public void Precedence_IsTileComponentThenTileThenMainComponentThenMain()
    {
        var bytes = new Synthetic(tiles: 2, components: 3)
            .Main(Coc(1, levels: 2), Qcc(1, guard: 2))
            .Part(0, 0)
            .Part(1, 0, Cod(levels: 3), Coc(2, levels: 4), Qcd(guard: 3), Qcc(2, guard: 4))
            .Build();

        var header = CodestreamReader.Read(bytes);

        header.Tiles[0].ComponentCoding.Select(c => c.DecompositionLevels).ShouldBe([1, 2, 1]);
        header.Tiles[0].ComponentQuantization.Select(q => q.GuardBits).ShouldBe([1, 2, 1]);
        header.Tiles[0].ComponentCoding.ShouldBeSameAs(header.ComponentCoding);
        header.Tiles[1].ComponentCoding.Select(c => c.DecompositionLevels).ShouldBe([3, 3, 4]);
        header.Tiles[1].ComponentQuantization.Select(q => q.GuardBits).ShouldBe([3, 3, 4]);
        header.MinimumDecompositionLevels.ShouldBe(1);
    }

    /// <summary>A tile's COD gives its layers, progression order, transform and SOP and EPH bits; the others keep the main header's.</summary>
    [Fact]
    public void ATilesCod_GivesItsLayersOrderAndTransform()
    {
        var bytes = new Synthetic(tiles: 2, components: 3)
            .Part(0, 0, Cod(layers: 4, order: 2, mct: true))
            .Part(1, 0, Coc(0, levels: 2))
            .Build();

        var header = CodestreamReader.Read(bytes);

        header.Tiles[0].Layers.ShouldBe(4);
        header.Tiles[0].Progression.ShouldBe(ProgressionOrder.Rpcl);
        header.Tiles[0].MultipleComponentTransform.ShouldBeTrue();
        header.Tiles[1].Layers.ShouldBe(1);
        header.Tiles[1].Progression.ShouldBe(ProgressionOrder.Lrcp);
        header.Tiles[1].MultipleComponentTransform.ShouldBeFalse();
    }

    [Theory]
    // The first tile must reach the image, across and down.
    [InlineData(100, 100, 16, 16, 0, 0, 16, 0)]
    [InlineData(100, 100, 16, 16, 0, 0, 0, 16)]
    [InlineData(100, 100, 16, 16, 0, 0, 20, 0)]
    public void Siz_AFirstTileShortOfTheImage_IsInvalid(int x1, int y1, int tileWidth, int tileHeight, int tileX0, int tileY0, int x0, int y0)
    {
        var bytes = new Synthetic(tiles: 1)
        {
            X0 = x0, Y0 = y0, X1 = x1, Y1 = y1, TileWidth = tileWidth, TileHeight = tileHeight, TileX0 = tileX0, TileY0 = tileY0,
        }.Part(0, 0).Build();

        Should.Throw<InvalidDataException>(() => CodestreamReader.Read(bytes)).Message.ShouldContain("does not reach");
    }

    [Fact]
    public void Siz_MoreTilesThanIsotCanNumber_IsInvalid()
    {
        var bytes = new Synthetic(tiles: 1) { X1 = 65_536, Y1 = 1, TileWidth = 1, TileHeight = 1 }.Part(0, 0).Build();

        Should.Throw<InvalidDataException>(() => CodestreamReader.Read(bytes)).Message.ShouldContain("tiles");
    }

    [Fact]
    public void Siz_MoreTileComponentsThanTheCeiling_IsInvalid()
    {
        var bytes = new Synthetic(tiles: 1, components: 256) { X1 = 20_000, Y1 = 1, TileWidth = 1, TileHeight = 1 }
            .Part(0, 0).Build();

        Should.Throw<InvalidDataException>(() => CodestreamReader.Read(bytes)).Message.ShouldContain("tile-component");
    }

    /// <summary>A declared tile count is not proof of tiles: nothing is allocated by it until each has a part.</summary>
    [Fact]
    public void Siz_TilesWithoutParts_AreInvalid_AndCostNothingByTheirNumber()
    {
        var bytes = new Synthetic(tiles: 1) { X1 = 65_535, Y1 = 1, TileWidth = 1, TileHeight = 1 }.Part(0, 0).Build();

        var before = GC.GetAllocatedBytesForCurrentThread();
        Should.Throw<InvalidDataException>(() => CodestreamReader.Read(bytes)).Message.ShouldContain("tile-part");
        // 65,535 tiles' headers would be megabytes.
        (GC.GetAllocatedBytesForCurrentThread() - before).ShouldBeLessThan(256 * 1024);
    }

    [Theory]
    [InlineData(2, 0)] // Isot past the tile count.
    [InlineData(0, 1)] // A tile whose first part is numbered 1.
    public void SotOutOfOrder_IsInvalid(int tile, int part)
    {
        var bytes = new Synthetic(tiles: 2).Part(tile, part).Part(1, 0).Build();

        Should.Throw<InvalidDataException>(() => CodestreamReader.Read(bytes));
    }

    [Theory]
    [InlineData(0)] // Repeated.
    [InlineData(2)] // Skipped.
    public void TilePartNumbers_CountFromZeroWithoutGaps(int second)
    {
        var bytes = new Synthetic(tiles: 1).Part(0, 0).Part(0, second).Build();

        Should.Throw<InvalidDataException>(() => CodestreamReader.Read(bytes)).Message.ShouldContain("tile-part");
    }

    [Fact]
    public void ATileWithNoPart_IsInvalid()
    {
        var bytes = new Synthetic(tiles: 2).Part(0, 0).Part(0, 1).Build();

        Should.Throw<InvalidDataException>(() => CodestreamReader.Read(bytes));
    }

    [Theory]
    [InlineData(5000)] // Past the end of the codestream.
    [InlineData(1)] // Shorter than the SOT marker segment.
    [InlineData(uint.MaxValue)]
    public void Psot_ThatDoesNotFit_IsInvalid(uint psot)
    {
        var bytes = new Synthetic(tiles: 1).Part(0, 0).Build();
        BinaryPrimitives.WriteUInt32BigEndian(bytes.AsSpan(IndexOf(bytes, 0xFF90) + 6), psot);

        Should.Throw<InvalidDataException>(() => CodestreamReader.Read(bytes)).Message.ShouldContain("Psot");
    }

    [Theory]
    [InlineData(10)] // Cuts the SOT's TPsot off.
    [InlineData(13)] // Cuts inside the tile-part header marker.
    public void ACodestreamCutInATilePartHeader_IsInvalid(int keepFromSot)
    {
        var bytes = new Synthetic(tiles: 1).Part(0, 0, Cod()).Build();
        var cut = bytes[..(IndexOf(bytes, 0xFF90) + keepFromSot)];
        BinaryPrimitives.WriteUInt32BigEndian(cut.AsSpan(IndexOf(cut, 0xFF90) + 6), 0);

        Should.Throw<InvalidDataException>(() => CodestreamReader.Read(cut));
    }

    /// <summary>A header segment, or the SOD, that runs past the tile-part's Psot.</summary>
    [Theory]
    [InlineData(14)] // Psot ends inside the COD segment.
    [InlineData(26)] // Psot ends at the SOD.
    public void ATilePartHeaderPastItsPsot_IsInvalid(int psot)
    {
        var bytes = new Synthetic(tiles: 1).Part(0, 0, Cod()).Build();
        BinaryPrimitives.WriteUInt32BigEndian(bytes.AsSpan(IndexOf(bytes, 0xFF90) + 6), (uint)psot);

        Should.Throw<InvalidDataException>(() => CodestreamReader.Read(bytes));
    }

    [Fact]
    public void PsotZero_RunsToTheEndOfTheCodestream()
    {
        var bytes = new Synthetic(tiles: 1).Part(0, 0).Build();
        BinaryPrimitives.WriteUInt32BigEndian(bytes.AsSpan(IndexOf(bytes, 0xFF90) + 6), 0);

        var part = CodestreamReader.Read(bytes).TileParts.ShouldHaveSingleItem();

        (part.Start + part.Length).ShouldBe(bytes.Length);
    }

    [Fact]
    public void AMarkerSegmentBetweenTileParts_IsInvalid()
    {
        var bytes = new Synthetic(tiles: 2).Part(0, 0).Loose(Cod()).Part(1, 0).Build();

        Should.Throw<InvalidDataException>(() => CodestreamReader.Read(bytes)).Message.ShouldContain("between tile-parts");
    }

    [Theory]
    [InlineData("cod")]
    [InlineData("coc")]
    [InlineData("qcd")]
    [InlineData("qcc")]
    public void StylesInALaterTilePart_AreInvalid(string marker)
    {
        var segment = marker switch { "cod" => Cod(), "coc" => Coc(0), "qcd" => Qcd(), _ => Qcc(0) };
        var bytes = new Synthetic(tiles: 1).Part(0, 0).Part(0, 1, segment).Build();

        Should.Throw<InvalidDataException>(() => CodestreamReader.Read(bytes)).Message.ShouldContain("first");
    }

    [Theory]
    [InlineData(0xFF5F, "POC")]
    [InlineData(0xFF5E, "RGN")]
    [InlineData(0xFF61, "PPT")]
    public void PocRgnAndPpt_AreRefusedByName(int marker, string name)
    {
        var bytes = new Synthetic(tiles: 1).Part(0, 0, Segment((ushort)marker, 0, 0, 0)).Build();

        Should.Throw<NotSupportedException>(() => CodestreamReader.Read(bytes)).Message.ShouldContain(name);
    }

    /// <summary>Every tile's styles are checked as the main header's are.</summary>
    [Theory]
    [InlineData("code-block style")]
    [InlineData("precinct")]
    [InlineData("SOP")]
    [InlineData("9/7")]
    [InlineData("5/3")]
    public void ATilesStyles_AreCheckedToo(string what)
    {
        byte[][] own = what switch
        {
            "code-block style" => [Cod(style: 0x04)],
            "precinct" => [Cod(precincts: true)],
            "SOP" => [Cod(scod: 0x02)],
            // The main QCD is unquantized, which the 9/7 does not take; and the 5/3 takes no scalar steps.
            "9/7" => [Cod(transform: 0)],
            _ => [Segment(0xFF5C, 0x22, 0, 0, 0, 0, 0, 0)],
        };
        var bytes = new Synthetic(tiles: 2).Part(0, 0).Part(1, 0, own).Build();

        Should.Throw<NotSupportedException>(() => CodestreamReader.Read(bytes)).Message.ShouldContain(what);
    }

    [Fact]
    public void ATilesComponentTransform_NeedsThreeComponentsOnOneWavelet()
    {
        var gray = new Synthetic(tiles: 2).Part(0, 0).Part(1, 0, Cod(mct: true)).Build();
        Should.Throw<InvalidDataException>(() => CodestreamReader.Read(gray)).Message.ShouldContain("three");

        var mixed = new Synthetic(tiles: 2, components: 3).Part(0, 0)
            .Part(1, 0, Cod(mct: true), Coc(1, transform: 0), Segment(0xFF5D, 1, 0x22, 0x40, 0, 0x40, 0, 0x40, 0, 0x40, 0)).Build();
        Should.Throw<InvalidDataException>(() => CodestreamReader.Read(mixed)).Message.ShouldContain("wavelet");
    }

    // --- Synthesised codestreams ---

    private static byte[] Segment(ushort marker, params int[] body)
    {
        var bytes = new byte[4 + body.Length];
        BinaryPrimitives.WriteUInt16BigEndian(bytes, marker);
        BinaryPrimitives.WriteUInt16BigEndian(bytes.AsSpan(2), (ushort)(body.Length + 2));
        for (var i = 0; i < body.Length; i++) bytes[4 + i] = (byte)body[i];
        return bytes;
    }

    private static byte[] Cod(int levels = 1, int layers = 1, int order = 0, bool mct = false, int style = 0,
        int transform = 1, int scod = 0, bool precincts = false)
    {
        var body = new List<int> { precincts ? scod | 1 : scod, order, layers >> 8, layers, mct ? 1 : 0, levels, 4, 4, style, transform };
        if (precincts) body.AddRange(Enumerable.Repeat(0x77, levels + 1));
        return Segment(0xFF52, [.. body]);
    }

    private static byte[] Coc(int component, int levels = 1, int transform = 1) =>
        Segment(0xFF53, component, 0, levels, 4, 4, 0, transform);

    /// <summary>Unquantized, with enough exponents for any level count these tests give.</summary>
    private static int[] Exponents(int guard) => [guard << 5, .. Enumerable.Repeat(8 << 3, 16)];

    private static byte[] Qcd(int guard = 1) => Segment(0xFF5C, Exponents(guard));

    private static byte[] Qcc(int component, int guard = 1) => Segment(0xFF5D, [component, .. Exponents(guard)]);

    private static int IndexOf(byte[] bytes, int marker)
    {
        for (var i = 0; i + 1 < bytes.Length; i++)
        {
            if (bytes[i] == marker >> 8 && bytes[i + 1] == (marker & 0xFF)) return i;
        }

        throw new InvalidOperationException("no such marker");
    }

    /// <summary>
    /// SOC, SIZ, COD and QCD (one level, 5/3, one guard bit) and whatever <see cref="Main"/> adds, then the
    /// tile-parts as given, each with one byte of data, then EOC. By default one tile per 16 samples across.
    /// </summary>
    private sealed class Synthetic(int tiles, int components = 1)
    {
        private readonly List<byte[]> _main = [];
        private readonly List<byte[]> _parts = [];

        public int X0 { get; init; }
        public int Y0 { get; init; }
        public int X1 { get; init; } = tiles * 16;
        public int Y1 { get; init; } = 16;
        public int TileWidth { get; init; } = 16;
        public int TileHeight { get; init; } = 16;
        public int TileX0 { get; init; }
        public int TileY0 { get; init; }

        public Synthetic Main(params byte[][] segments)
        {
            _main.AddRange(segments);
            return this;
        }

        public Synthetic Part(int tile, int part, params byte[][] header)
        {
            var bytes = new List<byte>();
            var length = 12 + header.Sum(s => s.Length) + 3;
            bytes.AddRange([0xFF, 0x90, 0, 10, (byte)(tile >> 8), (byte)tile]);
            bytes.AddRange([(byte)(length >> 24), (byte)(length >> 16), (byte)(length >> 8), (byte)length, (byte)part, 0]);
            foreach (var segment in header) bytes.AddRange(segment);
            bytes.AddRange([0xFF, 0x93, 0]);
            _parts.Add([.. bytes]);
            return this;
        }

        /// <summary>Bytes that stand between tile-parts.</summary>
        public Synthetic Loose(byte[] bytes)
        {
            _parts.Add(bytes);
            return this;
        }

        public byte[] Build()
        {
            var siz = new List<int> { 0, 0 };
            foreach (var value in (int[])[X1, Y1, X0, Y0, TileWidth, TileHeight, TileX0, TileY0])
                siz.AddRange([value >> 24, value >> 16, value >> 8, value]);
            siz.AddRange([components >> 8, components]);
            for (var c = 0; c < components; c++) siz.AddRange([7, 1, 1]);

            var bytes = new List<byte> { 0xFF, 0x4F };
            bytes.AddRange(Segment(0xFF51, [.. siz]));
            bytes.AddRange(Cod());
            bytes.AddRange(Qcd());
            foreach (var segment in _main) bytes.AddRange(segment);
            foreach (var part in _parts) bytes.AddRange(part);
            bytes.AddRange([0xFF, 0xD9]);
            return [.. bytes];
        }
    }
}
