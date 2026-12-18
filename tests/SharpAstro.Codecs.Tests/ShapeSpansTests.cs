using SharpAstro.Raster;
using Xunit;

namespace SharpAstro.Codecs.Tests;

/// <summary>
/// <see cref="ShapeSpans"/> on its own: what a sink is given. What the spans draw is <see cref="RgbaImageDrawingTests"/>'s
/// to hold, since <see cref="RgbaImage"/> draws its lines and ellipses through these walks.
/// </summary>
public class ShapeSpansTests
{
    private struct Recorder(List<(int X0, int Y0, int X1, int Y1)> spans) : ISpanSink
    {
        public int Count;

        public void Fill(int x0, int y0, int x1, int y1)
        {
            spans.Add((x0, y0, x1, y1));
            Count++;
        }
    }

    private static List<(int X0, int Y0, int X1, int Y1)> Walk(Action<List<(int, int, int, int)>> walk)
    {
        var spans = new List<(int X0, int Y0, int X1, int Y1)>();
        walk(spans);
        return spans;
    }

    private static List<(int X0, int Y0, int X1, int Y1)> Fill(int x0, int y0, int x1, int y1) => Walk(s =>
    {
        var sink = new Recorder(s);
        ShapeSpans.FilledEllipse(x0, y0, x1, y1, ref sink);
    });

    private static List<(int X0, int Y0, int X1, int Y1)> Outline(int x0, int y0, int x1, int y1, float stroke) => Walk(s =>
    {
        var sink = new Recorder(s);
        ShapeSpans.EllipseOutline(x0, y0, x1, y1, stroke, ref sink);
    });

    private static HashSet<(int X, int Y)> Pixels(IEnumerable<(int X0, int Y0, int X1, int Y1)> spans)
    {
        var set = new HashSet<(int, int)>();
        foreach (var (x0, y0, x1, y1) in spans)
            for (var y = y0; y < y1; y++)
                for (var x = x0; x < x1; x++)
                    Assert.True(set.Add((x, y)), $"({x}, {y}) is given twice");
        return set;
    }

    private static readonly (int X0, int Y0, int X1, int Y1)[] Boxes =
        [(0, 0, 10, 10), (0, 0, 9, 9), (3, 5, 15, 8), (-20, -7, 31, 40), (0, 0, 2, 2), (0, 0, 101, 60), (40, 30, 10, 10)];

    [Fact]
    public void TheSinkIsPassedByRef_SoAStructSinkKeepsWhatItCounted()
    {
        var spans = new List<(int, int, int, int)>();
        var sink = new Recorder(spans);
        ShapeSpans.FilledEllipse(0, 0, 10, 10, ref sink);
        ShapeSpans.EllipseOutline(0, 0, 10, 10, 3f, ref sink);
        ShapeSpans.Line(0, 0, 9, 4, 1, ref sink);

        Assert.True(sink.Count > 0);
        Assert.Equal(spans.Count, sink.Count);
    }

    [Fact]
    public void NoSpanIsEmpty()
    {
        foreach (var (x0, y0, x1, y1) in RgbaImageDrawingTests.Lines())
            foreach (var t in new[] { 1, 2, 3 })
                foreach (var span in Walk(s => { var sink = new Recorder(s); ShapeSpans.Line(x0, y0, x1, y1, t, ref sink); }))
                    Assert.True(span.X1 > span.X0 && span.Y1 > span.Y0, $"line ({x0}, {y0}) to ({x1}, {y1}), thickness {t}: empty span {span}");

        foreach (var (x0, y0, x1, y1) in Boxes)
        {
            foreach (var span in Fill(x0, y0, x1, y1))
                Assert.True(span.X1 > span.X0 && span.Y1 > span.Y0, $"fill {(x0, y0, x1, y1)}: empty span {span}");
            foreach (var stroke in new[] { 1f, 2f, 3f, 5f, 9f })
                foreach (var span in Outline(x0, y0, x1, y1, stroke))
                    Assert.True(span.X1 > span.X0 && span.Y1 > span.Y0, $"outline {(x0, y0, x1, y1)}, stroke {stroke}: empty span {span}");
        }
    }

    [Fact]
    public void AFilledRowIsOneSpan_AndAnOutlineRowAtMostTwoThatDoNotTouch()
    {
        foreach (var (x0, y0, x1, y1) in Boxes)
        {
            foreach (var row in Fill(x0, y0, x1, y1).GroupBy(s => s.Y0))
                Assert.Single(row);

            foreach (var stroke in new[] { 1f, 2f, 3f, 5f, 9f })
                foreach (var row in Outline(x0, y0, x1, y1, stroke).GroupBy(s => s.Y0))
                {
                    var spans = row.OrderBy(s => s.X0).ToArray();
                    Assert.All(spans, s => Assert.Equal(row.Key + 1, s.Y1));
                    Assert.InRange(spans.Length, 1, 2);
                    if (spans.Length == 2)
                        Assert.True(spans[0].X1 < spans[1].X0, $"outline {(x0, y0, x1, y1)}, stroke {stroke}, row {row.Key}: the two sides meet");
                }
        }
    }

    [Theory]
    [InlineData(2)]
    [InlineData(4)]
    [InlineData(6)]
    public void AnOutlineAndTheFillOfTheShrunkEllipse_AreTheFillOfTheGrownOne(int stroke)
    {
        // The stroke is centred on the edge: an even stroke grows and shrinks the box by whole pixels, so both of those
        // ellipses are boxes this walk can fill too.
        var h = stroke / 2;
        foreach (var (x0, y0, x1, y1) in Boxes.Where(b => b.X1 - b.X0 > 2 * h + 1 && b.Y1 - b.Y0 > 2 * h + 1))
        {
            var ring = Pixels(Outline(x0, y0, x1, y1, stroke));
            var inner = Pixels(Fill(x0 + h, y0 + h, x1 - h, y1 - h));
            var outer = Pixels(Fill(x0 - h, y0 - h, x1 + h, y1 + h));

            Assert.Empty(ring.Intersect(inner));
            Assert.True(outer.SetEquals(ring.Union(inner)), $"{(x0, y0, x1, y1)}, stroke {stroke}");
        }
    }

    [Fact]
    public void AnAxisAlignedLine_IsOneSpan()
    {
        var spans = Walk(s => { var sink = new Recorder(s); ShapeSpans.Line(5, 10, 20, 10, 3, ref sink); });
        Assert.Equal((5, 9, 21, 12), Assert.Single(spans));
    }
}
