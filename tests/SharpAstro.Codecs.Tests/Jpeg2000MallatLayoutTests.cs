using SharpAstro.Jpeg2000;
using Shouldly;

namespace SharpAstro.Codecs.Tests;

/// <summary>
/// <see cref="MallatLayout"/>: the decoded bands of a tile-component, placed in one plane at the decoded
/// resolution, must cover every cell of that plane exactly once and nothing outside it. That is what lets a
/// reconstruction work in place later, so it is checked on every fixture at reductions 0 to 2 and on
/// geometries at even and odd origins, which the fixtures (all at the origin) cannot reach.
/// </summary>
public class Jpeg2000MallatLayoutTests
{
    private static string Fixtures(string folder) => Path.Combine(AppContext.BaseDirectory, "Fixtures", folder);

    public static IEnumerable<TheoryDataRow<string, string>> FixtureFiles()
    {
        foreach (var folder in new[] { "jpeg2000", "jpeg2000-lossy", "jpeg2000-raw" })
        {
            var directory = Fixtures(folder);
            if (!Directory.Exists(directory)) continue;
            foreach (var file in Directory.EnumerateFiles(directory).Order())
            {
                var extension = Path.GetExtension(file);
                if (extension is ".j2k" or ".jp2") yield return new(folder, Path.GetFileName(file));
            }
        }
    }

    [Theory]
    [MemberData(nameof(FixtureFiles))]
    public void EveryFixture_TilesThePlaneExactly_AtReduceZeroToTwo(string folder, string file)
    {
        var data = File.ReadAllBytes(Path.Combine(Fixtures(folder), file));
        var codestream = data.AsSpan();
        if (Jp2Reader.LooksLikeJp2(data))
        {
            var layout = Jp2Reader.Read(data);
            codestream = codestream.Slice(layout.CodestreamStart, layout.CodestreamLength);
        }

        var header = CodestreamReader.Read(codestream);
        var levels = header.ComponentCoding.Min(c => c.DecompositionLevels);

        for (var reduce = 0; reduce <= 2; reduce++)
        {
            var decoded = levels - Math.Min(reduce, levels) + 1;
            for (var c = 0; c < header.Siz.Components.Length; c++)
            {
                var resolutions = header.ComponentCoding[c].ResolutionCount - Math.Min(reduce, levels);
                var tile = TileComponent.Build(
                    header, c, Jpeg2000SampleBudget.Unmetered(), resolutions, deferBandArrays: true);
                resolutions.ShouldBe(decoded);
                AssertTiles(tile, resolutions);
            }
        }
    }

    /// <summary>Origins even and odd, odd sizes, one wide, one high, one sample, and no decomposition at all.</summary>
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
    public void SyntheticGeometries_TileThePlaneExactly(int x0, int y0, int x1, int y1, int levels)
    {
        var tile = Synthetic(new Rect(x0, y0, x1, y1), levels);
        for (var resolutions = 1; resolutions <= levels + 1; resolutions++)
            AssertTiles(tile, resolutions);
    }

    [Fact]
    public void ABandThatDoesNotFillItsQuadrant_IsRefusedByName()
    {
        var tile = Synthetic(new Rect(0, 0, 37, 23), 2);
        var hl = tile.Resolutions[2].Bands.Single(b => b.Kind == BandKind.Hl);
        var wrong = Band(BandKind.Hl, new Rect(0, 0, hl.Bounds.Width + 1, hl.Bounds.Height));
        tile.Resolutions[2].Bands[Array.IndexOf(tile.Resolutions[2].Bands, hl)] = wrong;

        var error = Should.Throw<InvalidOperationException>(() => MallatLayout.Build(tile, 3));
        error.Message.ShouldContain("Hl");
        error.Message.ShouldContain("resolution 2");
    }

    [Fact]
    public void ALevelAReducedDecodeLeavesOut_GetsNoPlace()
    {
        var tile = Synthetic(new Rect(0, 0, 37, 23), 3);
        var layout = MallatLayout.Build(tile, 2);

        layout.Width.ShouldBe(tile.Resolutions[1].Bounds.Width);
        layout.Height.ShouldBe(tile.Resolutions[1].Bounds.Height);
        Should.Throw<IndexOutOfRangeException>(() => layout.PlaceOf(2, 0));
    }

    [Fact]
    public void AnOwnArrayBand_IsOffsetZero_StrideItsWidth()
    {
        var header = CodestreamReader.Read(File.ReadAllBytes(Path.Combine(Fixtures("jpeg2000"), "odd37x23.j2k")));
        var tile = TileComponent.Build(header, 0, Jpeg2000SampleBudget.Unmetered(), header.ComponentCoding[0].ResolutionCount);
        foreach (var band in tile.Resolutions.SelectMany(r => r.Bands))
        {
            band.Offset.ShouldBe(0);
            band.Stride.ShouldBe(band.Bounds.Width);
        }
    }

    private static void AssertTiles(TileComponent tile, int resolutions)
    {
        var layout = MallatLayout.Build(tile, resolutions);
        var top = tile.Resolutions[resolutions - 1].Bounds;
        layout.Width.ShouldBe(top.Width);
        layout.Height.ShouldBe(top.Height);
        layout.Stride.ShouldBe(top.Width);

        var covered = new int[layout.Width * layout.Height];
        for (var r = 0; r < resolutions; r++)
        {
            var bands = tile.Resolutions[r].Bands;
            for (var b = 0; b < bands.Length; b++)
            {
                var (x, y) = layout.PlaceOf(r, b);
                var size = bands[b].Bounds;
                if (size.IsEmpty) continue;

                x.ShouldBeGreaterThanOrEqualTo(0);
                y.ShouldBeGreaterThanOrEqualTo(0);
                (x + size.Width).ShouldBeLessThanOrEqualTo(layout.Width, $"{bands[b].Kind} of resolution {r} runs past the plane's right edge");
                (y + size.Height).ShouldBeLessThanOrEqualTo(layout.Height, $"{bands[b].Kind} of resolution {r} runs past the plane's bottom edge");

                layout.OffsetOf(r, b).ShouldBe(y * layout.Stride + x);
                for (var j = 0; j < size.Height; j++)
                    for (var i = 0; i < size.Width; i++)
                        covered[(y + j) * layout.Width + x + i]++;
            }
        }

        for (var i = 0; i < covered.Length; i++)
            covered[i].ShouldBe(1, $"cell ({i % layout.Width}, {i / layout.Width}) of the {layout.Width}x{layout.Height} plane");
    }

    /// <summary>A tile-component built the way T.800 B-14 and B-15 say, with no codestream behind it.</summary>
    private static TileComponent Synthetic(Rect bounds, int levels)
    {
        var resolutions = new Resolution[levels + 1];
        for (var r = 0; r <= levels; r++)
        {
            var scale = levels - r;
            var resolutionBounds = new Rect(
                CeilDiv(bounds.X0, 1 << scale), CeilDiv(bounds.Y0, 1 << scale),
                CeilDiv(bounds.X1, 1 << scale), CeilDiv(bounds.Y1, 1 << scale));

            var kinds = r == 0 ? new[] { BandKind.Ll } : [BandKind.Hl, BandKind.Lh, BandKind.Hh];
            var level = r == 0 ? levels : levels - r + 1;
            resolutions[r] = new Resolution
            {
                Index = r,
                Bounds = resolutionBounds,
                Bands = kinds.Select(k => Band(k, BandBounds(bounds, level, k))).ToArray(),
            };
        }

        return new TileComponent
        {
            Bounds = bounds,
            Resolutions = resolutions,
            Irreversible = false,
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
            CeilDiv(b.X0 - half * xob, d), CeilDiv(b.Y0 - half * yob, d),
            CeilDiv(b.X1 - half * xob, d), CeilDiv(b.Y1 - half * yob, d));
    }

    private static int CeilDiv(int a, int b) => (int)Math.Ceiling(a / (double)b);

    private static Subband Band(BandKind kind, Rect bounds) => new()
    {
        Kind = kind,
        Bounds = bounds,
        Exponent = 8,
        MagnitudeBits = 8,
        BlocksWide = 0,
        BlocksHigh = 0,
        Blocks = [],
        Irreversible = false,
        StepSize = 1f,
        Coefficients = [],
        Values = [],
        Offset = 0,
        Stride = bounds.Width,
    };
}
