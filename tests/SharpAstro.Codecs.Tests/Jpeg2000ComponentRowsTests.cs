using System.Runtime.InteropServices;
using SharpAstro.Jpeg2000;
using Shouldly;

namespace SharpAstro.Codecs.Tests;

/// <summary>
/// <see cref="ComponentRows{T}"/>: a tile-component a row at a time. The reference is the whole-plane reconstruction
/// the decoder uses (<see cref="InverseWavelet.ReconstructInPlace"/> and its 9/7 form), before the component
/// transform; every row must equal it, floats as bits. The other half is the cost, which no sample shows: each
/// code-block decoded once, only the first rows of blocks after the first row, and what is held following the width.
/// </summary>
public class Jpeg2000ComponentRowsTests
{
    private static string Fixtures(string folder) => Path.Combine(AppContext.BaseDirectory, "Fixtures", folder);

    public static IEnumerable<TheoryDataRow<string, string>> FixtureFiles() =>
        Jpeg2000FixtureFiles.In("jpeg2000", "jpeg2000-lossy", "jpeg2000-raw")
            .Select(file => new TheoryDataRow<string, string>(file.Folder, file.Name));

    [Theory]
    [MemberData(nameof(FixtureFiles))]
    public void EveryFixture_RowsEqualTheWholePlane_AtEveryReduction(string folder, string file)
    {
        var stream = Codestream.Of(folder, file);
        var levels = stream.Header.ComponentCoding.Min(c => c.DecompositionLevels);

        for (var reduce = 0; reduce <= levels; reduce++)
        {
            var reference = stream.Tiles(reduce);
            var streamed = stream.Tiles(reduce);
            for (var c = 0; c < reference.Length; c++)
            {
                var resolutions = reference[c].DecodedResolutions;
                var tier1 = new Tier1BlockRows(stream.TilePart, new BlockState());
                var calls = new List<(Subband, int)>();
                BlockRowLoader load = (band, row) =>
                {
                    calls.Add((band, row));
                    tier1.Load(band, row);
                };

                var context = $"{file} reduce {reduce} component {c}";
                if (reference[c].Irreversible)
                {
                    var plane = stream.DecodePlane<float>(reference[c]);
                    InverseWavelet.ReconstructInPlaceIrreversible(reference[c], resolutions, plane);
                    ShouldEqualRows(ComponentRows.Irreversible(streamed[c], resolutions, load), plane, context);
                }
                else
                {
                    var plane = stream.DecodePlane<int>(reference[c]);
                    InverseWavelet.ReconstructInPlace(reference[c], resolutions, plane);
                    ShouldEqualRows(ComponentRows.Reversible(streamed[c], resolutions, load), plane, context);
                }

                calls.Distinct().Count().ShouldBe(calls.Count, context + ": a block row was decoded twice");
                var bands = streamed[c].Resolutions.Take(resolutions).SelectMany(r => r.Bands).ToArray();
                calls.Count.ShouldBe(bands.Sum(b => b.BlocksHigh), context + ": not every block row was decoded");
                tier1.BlocksDecoded.ShouldBe(bands.Sum(b => b.Blocks.Count(block => block.PassCount > 0)), context);
            }
        }
    }

    /// <summary>The geometries of <see cref="Jpeg2000MallatLayoutTests"/>: origins even and odd, one wide, one high.</summary>
    [Theory]
    [InlineData(0, 0, 64, 64, 3)]
    [InlineData(0, 0, 37, 23, 2)]
    [InlineData(1, 1, 38, 24, 2)]
    [InlineData(1, 0, 38, 23, 3)]
    [InlineData(0, 1, 37, 24, 3)]
    [InlineData(3, 5, 40, 28, 4)]
    [InlineData(7, 7, 8, 8, 3)]
    [InlineData(5, 0, 6, 64, 4)]
    [InlineData(0, 5, 64, 6, 4)]
    [InlineData(0, 0, 1, 64, 3)]
    [InlineData(1, 0, 2, 64, 3)]
    [InlineData(0, 0, 64, 1, 3)]
    [InlineData(0, 1, 64, 2, 3)]
    [InlineData(0, 0, 1, 1, 3)]
    [InlineData(1, 1, 2, 2, 3)]
    [InlineData(0, 0, 37, 23, 0)]
    [InlineData(9, 9, 10, 10, 0)]
    [InlineData(2, 2, 3, 3, 5)]
    [InlineData(0, 3, 40, 200, 5)]
    [InlineData(13, 1, 141, 130, 5)]
    // One sample wide or high at an odd coordinate: a lone high-pass sample, along the rows, down them, both, and one
    // level further down.
    [InlineData(1, 0, 2, 8, 1)]
    [InlineData(0, 1, 8, 2, 1)]
    [InlineData(1, 1, 2, 2, 1)]
    [InlineData(1, 0, 2, 64, 2)]
    [InlineData(2, 0, 3, 40, 2)]
    [InlineData(0, 2, 40, 3, 2)]
    public void SyntheticGeometries_RowsEqualTheWholePlane(int x0, int y0, int x1, int y1, int levels)
    {
        foreach (var block in new[] { 4, 8 })
        {
            ShouldMatch(new Rect(x0, y0, x1, y1), levels, block, irreversible: false);
            ShouldMatch(new Rect(x0, y0, x1, y1), levels, block, irreversible: true);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void HeightsOneToForty_RowsEqualTheWholePlane_AtBothOriginParities(bool irreversible)
    {
        for (var height = 1; height <= 40; height++)
            foreach (var y0 in new[] { 0, 1, 2, 3 })
                foreach (var levels in new[] { 1, 2, 4 })
                    ShouldMatch(new Rect(y0 & 1, y0, (y0 & 1) + 19, y0 + height), levels, 4, irreversible);
    }

    [Theory]
    [InlineData("jpeg2000-lossy", "ia-addresssettingfo01miss-p1-crop512.jp2")]
    [InlineData("jpeg2000", "cblk4-struct64.j2k")]
    public void TheFirstRow_DecodesOnlyWhatItReaches(string folder, string file)
    {
        var stream = Codestream.Of(folder, file);
        var tile = stream.Tiles(0)[0];
        var bands = tile.Resolutions.SelectMany(r => r.Bands).ToArray();
        var tier1 = new Tier1BlockRows(stream.TilePart, new BlockState());
        var calls = new List<(Subband Band, int Row)>();
        BlockRowLoader load = (band, row) =>
        {
            calls.Add((band, row));
            tier1.Load(band, row);
        };

        // The number of block rows a band is asked for by the first image row: a few rows of the level, so one block
        // row of 64, two of 4.
        var reach = bands[0].Blocks[0].Bounds.Height >= 64 ? 1 : 3;

        Action first;
        Action rest;
        if (tile.Irreversible)
        {
            var rows = ComponentRows.Irreversible(tile, tile.DecodedResolutions, load);
            first = () => rows.NextRow();
            rest = () => { while (rows.RowsGiven < rows.Height) rows.NextRow(); };
        }
        else
        {
            var rows = ComponentRows.Reversible(tile, tile.DecodedResolutions, load);
            first = () => rows.NextRow();
            rest = () => { while (rows.RowsGiven < rows.Height) rows.NextRow(); };
        }

        calls.ShouldBeEmpty("nothing is decoded before the first row is asked for");
        first();
        calls.ShouldAllBe(call => call.Row < reach);
        var afterFirst = tier1.BlocksDecoded;
        var all = bands.Sum(b => b.Blocks.Count(block => block.PassCount > 0));
        afterFirst.ShouldBeLessThan(all);

        rest();
        tier1.BlocksDecoded.ShouldBe(all);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void WhatIsHeld_FollowsTheWidth_NotTheHeight(bool irreversible)
    {
        var low = Held(new Rect(0, 0, 200, 256), irreversible);
        var high = Held(new Rect(0, 0, 200, 1024), irreversible);

        high.ShouldBe(low);
        low.ShouldBeLessThan(200L * 256 * 4 / 2);

        static long Held(Rect bounds, bool irreversible)
        {
            var tile = Synthetic(bounds, levels: 3, block: 8, irreversible);
            BlockRowLoader none = (_, _) => { };
            return irreversible
                ? ComponentRows.Irreversible(tile, 4, none).HeldBytes
                : ComponentRows.Reversible(tile, 4, none).HeldBytes;
        }
    }

    /// <summary>
    /// The coded bytes of each band's last row of blocks are overwritten. No row above what those blocks reach through
    /// the wavelet may change: the rows there were finished before the blocks were decoded, or never read them. The
    /// pattern is <see cref="Jpeg2000ReducedResolutionTests.TheLevelsLeftOut_AreNeverDecoded"/>'s.
    /// </summary>
    [Theory]
    [InlineData("jpeg2000-lossy", "ia-addresssettingfo01miss-p1-crop512.jp2")]
    [InlineData("jpeg2000", "cblk4-struct64.j2k")]
    public void TheLastRowOfBlocks_ChangesNoRowAboveItsReach(string folder, string file)
    {
        var stream = Codestream.Of(folder, file);
        var tile = stream.Tiles(0)[0];
        var levels = tile.DecodedResolutions - 1;

        var corrupted = (byte[])stream.TilePart.ToArray().Clone();
        var overwritten = 0;
        var untouched = int.MaxValue;
        for (var r = 1; r <= levels; r++)
        {
            var depth = levels - r + 1;
            foreach (var band in tile.Resolutions[r].Bands)
            {
                if (band.BlocksHigh < 2) continue;

                // Band row v lands near image row v * 2^depth; a 9/7 sample reaches fewer than 4 rows at each level
                // above, which is under 8 * 2^depth image rows in all.
                var top = band.Blocks[(band.BlocksHigh - 1) * band.BlocksWide].Bounds.Y0;
                var reach = (top - 8) << depth;
                if (reach <= 0) continue;

                untouched = Math.Min(untouched, reach);
                for (var bx = 0; bx < band.BlocksWide; bx++)
                {
                    foreach (var (start, length) in band.Blocks[(band.BlocksHigh - 1) * band.BlocksWide + bx].Segments)
                    {
                        // 0x5A everywhere: never 0xFF, so no false marker is introduced into the body.
                        corrupted.AsSpan(start, length).Fill(0x5A);
                        overwritten += length;
                    }
                }
            }
        }

        overwritten.ShouldBeGreaterThan(0, "the last rows of blocks carried no coded data, so this proves nothing");

        var clean = Rows(stream.Tiles(0)[0], stream.TilePart);
        var spoiled = Rows(stream.Tiles(0)[0], corrupted);
        spoiled.Length.ShouldBe(clean.Length);

        for (var y = 0; y < untouched; y++)
            spoiled[y].ShouldEqualSamples(clean[y], $"row {y} of {clean.Length}, above the reach at {untouched}");
        Enumerable.Range(untouched, clean.Length - untouched).Any(y => !clean[y].AsSpan().SequenceEqual(spoiled[y]))
            .ShouldBeTrue("the overwritten blocks changed nothing, so this proves nothing");

        // The rows as bits, so one helper serves both wavelets.
        static int[][] Rows(TileComponent tile, ReadOnlyMemory<byte> data)
        {
            var tier1 = new Tier1BlockRows(data, new BlockState());
            var output = new List<int[]>();
            if (tile.Irreversible)
            {
                var rows = ComponentRows.Irreversible(tile, tile.DecodedResolutions, tier1.Load);
                while (rows.RowsGiven < rows.Height)
                    output.Add(MemoryMarshal.Cast<float, int>(rows.NextRow()).ToArray());
            }
            else
            {
                var rows = ComponentRows.Reversible(tile, tile.DecodedResolutions, tier1.Load);
                while (rows.RowsGiven < rows.Height) output.Add(rows.NextRow().ToArray());
            }

            return [.. output];
        }
    }

    [Fact]
    public void ARowPastTheLast_IsRefused()
    {
        var tile = Synthetic(new Rect(0, 0, 5, 3), levels: 1, block: 4, irreversible: false);
        var rows = ComponentRows.Reversible(tile, 2, (_, _) => { });
        for (var y = 0; y < 3; y++) rows.NextRow();

        Should.Throw<InvalidOperationException>(() => rows.NextRow());
    }

    /// <summary>
    /// T.800 F.3.7's one-sample signal, in every form that filters one: kept at an even index, halved at an odd one, for
    /// both filters. The 5/3's division rounds toward zero, as opj_decompress does.
    /// </summary>
    [Theory]
    [InlineData(-31, -15)]
    [InlineData(31, 15)]
    [InlineData(-30, -15)]
    [InlineData(1, 0)]
    public void ALoneSample_IsHalvedAtAnOddIndex(int value, int halved)
    {
        InverseWavelet.FilterForTests([value], 0, 1).ShouldEqualSamples([value]);
        InverseWavelet.FilterForTests([value], 1, 2).ShouldEqualSamples([halved]);
        InverseWavelet.FilterRowInPlace53ForTests([value], 1, 2).ShouldEqualSamples([halved]);
        InverseWavelet.Vertical53ForTests([value, value], 2, 1, 1).ShouldEqualSamples([halved, halved]);
        InverseWavelet.VerticalStrips53ForTests([value, value], 2, 1, 1).ShouldEqualSamples([halved, halved]);

        InverseWavelet.Filter97ForTests([value], 0, 1).ShouldEqualSamples([value]);
        InverseWavelet.Filter97ForTests([value], 1, 2).ShouldEqualSamples([value * 0.5f]);
        foreach (var vector in new[] { false, true })
        {
            InverseWavelet.FilterRow97ForTests([value], [], 0, 1, vector).ShouldEqualSamples([value]);
            InverseWavelet.FilterRow97ForTests([], [value], 1, 2, vector).ShouldEqualSamples([value * 0.5f]);
        }

        InverseWavelet.FilterRowInPlace97ForTests([], [value], 1, 2).ShouldEqualSamples([value * 0.5f]);
        foreach (var fused in new[] { false, true })
            InverseWavelet.Vertical97ForTests([value, value], 2, 1, 1, fused).ShouldEqualSamples([value * 0.5f, value * 0.5f]);
        InverseWavelet.VerticalStrips97ForTests([value, value], 2, 1, 1).ShouldEqualSamples([value * 0.5f, value * 0.5f]);
    }

    private static void ShouldMatch(Rect bounds, int levels, int block, bool irreversible)
    {
        for (var resolutions = 1; resolutions <= levels + 1; resolutions++)
        {
            var context = $"{bounds} levels {levels} block {block} resolutions {resolutions} {(irreversible ? "9/7" : "5/3")}";
            var reference = Synthetic(bounds, levels, block, irreversible);
            var streamed = Synthetic(bounds, levels, block, irreversible);
            if (irreversible) Compare<float>(reference, streamed, resolutions, r => (float)(r.NextDouble() * 2000 - 1000), context);
            else Compare<int>(reference, streamed, resolutions, r => r.Next(-1000, 1001), context);
        }
    }

    /// <summary>Random coefficients, the same in the whole plane and in the windows, in place of tier-1.</summary>
    private static void Compare<T>(
        TileComponent reference, TileComponent streamed, int resolutions, Func<Random, T> next, string context)
        where T : unmanaged
    {
        var random = new Random(resolutions * 7919 + reference.Bounds.Width * 31 + reference.Bounds.Height);
        var layout = MallatLayout.Build(reference, resolutions);
        var plane = new T[layout.Width * layout.Height];
        var coefficients = new Dictionary<(int, BandKind), T[]>();
        var identity = new Dictionary<Subband, (int, BandKind)>(ReferenceEqualityComparer.Instance);
        for (var r = 0; r < resolutions; r++)
        {
            for (var b = 0; b < reference.Resolutions[r].Bands.Length; b++)
            {
                var band = reference.Resolutions[r].Bands[b];
                var values = new T[band.Bounds.Area];
                for (var i = 0; i < values.Length; i++) values[i] = next(random);
                coefficients[(r, band.Kind)] = values;
                identity[streamed.Resolutions[r].Bands[b]] = (r, band.Kind);
                for (var y = 0; y < band.Bounds.Height; y++)
                    values.AsSpan(y * band.Bounds.Width, band.Bounds.Width)
                        .CopyTo(plane.AsSpan(layout.OffsetOf(r, b) + y * layout.Stride));
            }
        }

        BlockRowLoader load = (band, blockRow) =>
        {
            var values = coefficients[identity[band]];
            var window = band.Irreversible ? (T[])(object)band.Values : (T[])(object)band.Coefficients;
            for (var bx = 0; bx < band.BlocksWide; bx++)
            {
                var area = band.Blocks[blockRow * band.BlocksWide + bx].Bounds;
                for (var y = area.Y0; y < area.Y1; y++)
                    for (var x = area.X0; x < area.X1; x++)
                        window[band.Offset + (y - band.Bounds.Y0) * band.Stride + (x - band.Bounds.X0)] =
                            values[(y - band.Bounds.Y0) * band.Bounds.Width + (x - band.Bounds.X0)];
            }
        };

        if (typeof(T) == typeof(float))
            InverseWavelet.ReconstructInPlaceIrreversible(reference, resolutions, (float[])(object)plane);
        else InverseWavelet.ReconstructInPlace(reference, resolutions, (int[])(object)plane);

        if (typeof(T) == typeof(float))
            ShouldEqualRows(ComponentRows.Irreversible(streamed, resolutions, load), (float[])(object)plane, context);
        else ShouldEqualRows(ComponentRows.Reversible(streamed, resolutions, load), (int[])(object)plane, context);
    }

    /// <summary>Every row against its row of the plane, as bits.</summary>
    private static void ShouldEqualRows<T>(ComponentRows<T> rows, T[] plane, string context) where T : unmanaged
    {
        for (var y = 0; y < rows.Height; y++)
        {
            var actual = MemoryMarshal.Cast<T, int>(rows.NextRow());
            var expected = MemoryMarshal.Cast<T, int>(plane.AsSpan(y * rows.Width, rows.Width));
            if (!actual.SequenceEqual(expected))
            {
                var x = actual.CommonPrefixLength(expected);
                Assert.Fail($"{context}: row {y} of {rows.Height} differs first at column {x} of {rows.Width}: " +
                    $"bits {actual[x]:X8}, the whole plane has {expected[x]:X8}");
            }
        }

        rows.RowsGiven.ShouldBe(rows.Height, context);
    }

    /// <summary>A codestream and its tile-part, ready to be read into tiles any number of times.</summary>
    private sealed record Codestream(CodestreamHeader Header, ReadOnlyMemory<byte> TilePart)
    {
        public static Codestream Of(string folder, string file)
        {
            var data = File.ReadAllBytes(Path.Combine(Fixtures(folder), file)).AsMemory();
            if (Jp2Reader.LooksLikeJp2(data.Span))
            {
                var layout = Jp2Reader.Read(data.Span);
                data = data.Slice(layout.CodestreamStart, layout.CodestreamLength);
            }

            var header = CodestreamReader.Read(data.Span);
            var part = header.TileParts[0];
            return new Codestream(header, data.Slice(part.Start, part.Length));
        }

        /// <summary>Every component's tile at a reduction, tier-2 read, with no band arrays yet.</summary>
        public TileComponent[] Tiles(int reduce)
        {
            var tiles = Enumerable.Range(0, Header.Siz.Components.Length)
                .Select(c => TileComponent.Build(Header, c, Jpeg2000SampleBudget.Unmetered(),
                    Header.ComponentCoding[c].ResolutionCount - reduce, deferBandArrays: true))
                .ToArray();
            Tier2.ReadPackets(Header, tiles, TilePart.Span);
            return tiles;
        }

        /// <summary>Tier-1 over every decoded block into one plane in the Mallat layout, as the decoder does it.</summary>
        public T[] DecodePlane<T>(TileComponent tile) where T : unmanaged
        {
            var layout = MallatLayout.Build(tile, tile.DecodedResolutions);
            var plane = new T[layout.Width * layout.Height];
            var state = new BlockState();
            for (var r = 0; r < tile.DecodedResolutions; r++)
            {
                for (var b = 0; b < tile.Resolutions[r].Bands.Length; b++)
                {
                    var band = tile.Resolutions[r].Bands[b];
                    if (band.Irreversible) band.Values = (float[])(object)plane;
                    else band.Coefficients = (int[])(object)plane;
                    band.Offset = layout.OffsetOf(r, b);
                    band.Stride = layout.Stride;
                    foreach (var block in band.Blocks) BlockDecoder.Decode(band, block, TilePart.Span, state);
                }
            }

            return plane;
        }
    }

    /// <summary>A tile-component built the way T.800 B-7, B-14 and B-15 say, with no codestream behind it.</summary>
    private static TileComponent Synthetic(Rect bounds, int levels, int block, bool irreversible)
    {
        var resolutions = new Resolution[levels + 1];
        for (var r = 0; r <= levels; r++)
        {
            var scale = levels - r;
            var kinds = r == 0 ? new[] { BandKind.Ll } : [BandKind.Hl, BandKind.Lh, BandKind.Hh];
            var level = r == 0 ? levels : levels - r + 1;
            resolutions[r] = new Resolution
            {
                Index = r,
                Bounds = new Rect(
                    TileComponent.CeilDivPow2(bounds.X0, scale), TileComponent.CeilDivPow2(bounds.Y0, scale),
                    TileComponent.CeilDivPow2(bounds.X1, scale), TileComponent.CeilDivPow2(bounds.Y1, scale)),
                Bands = kinds.Select(k => Band(k, BandBounds(bounds, level, k), block, irreversible)).ToArray(),
            };
        }

        return new TileComponent
        {
            Bounds = bounds,
            Resolutions = resolutions,
            Irreversible = irreversible,
            DecodedResolutions = levels + 1,
        };
    }

    private static Rect BandBounds(Rect b, int level, BandKind kind)
    {
        if (level == 0) return b;
        var xob = kind is BandKind.Hl or BandKind.Hh ? 1 : 0;
        var yob = kind is BandKind.Lh or BandKind.Hh ? 1 : 0;
        var d = 1 << level;
        var half = 1 << (level - 1);
        return new Rect(
            TileComponent.CeilDiv(b.X0 - half * xob, d), TileComponent.CeilDiv(b.Y0 - half * yob, d),
            TileComponent.CeilDiv(b.X1 - half * xob, d), TileComponent.CeilDiv(b.Y1 - half * yob, d));
    }

    private static Subband Band(BandKind kind, Rect bounds, int block, bool irreversible)
    {
        // The code-block grid is anchored at the band's origin of coordinates, not at its corner.
        var wide = bounds.IsEmpty ? 0 : TileComponent.CeilDiv(bounds.X1, block) - TileComponent.FloorDiv(bounds.X0, block);
        var high = bounds.IsEmpty ? 0 : TileComponent.CeilDiv(bounds.Y1, block) - TileComponent.FloorDiv(bounds.Y0, block);
        var blocks = new CodeBlock[wide * high];
        for (var by = 0; by < high; by++)
        {
            for (var bx = 0; bx < wide; bx++)
            {
                var x = (TileComponent.FloorDiv(bounds.X0, block) + bx) * block;
                var y = (TileComponent.FloorDiv(bounds.Y0, block) + by) * block;
                blocks[by * wide + bx] = new CodeBlock(new Rect(
                    Math.Max(bounds.X0, x), Math.Max(bounds.Y0, y),
                    Math.Min(bounds.X1, x + block), Math.Min(bounds.Y1, y + block)));
            }
        }

        return new Subband
        {
            Kind = kind,
            Bounds = bounds,
            Exponent = 8,
            MagnitudeBits = 8,
            BlocksWide = wide,
            BlocksHigh = high,
            Blocks = blocks,
            Irreversible = irreversible,
            StepSize = 1f,
            Coefficients = [],
            Values = [],
            Offset = 0,
            Stride = bounds.Width,
        };
    }
}
