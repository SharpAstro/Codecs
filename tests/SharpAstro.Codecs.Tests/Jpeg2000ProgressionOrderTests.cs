using SharpAstro.Jpeg2000;
using Shouldly;

namespace SharpAstro.Codecs.Tests;

/// <summary>
/// The four T.800 B.12.1 progression orders beyond LRCP, one fixture pair per order: a lossless 5/3
/// RCT image (exact against its committed source raster) and a lossy 9/7 ICT one (within the
/// tolerance of <see cref="Jpeg2000IrreversibleTests"/> of live opj_decompress). Each has three
/// components, three layers, a code-block grid (so tag trees carry state) and five levels, so the
/// orders really do read the packets in different sequences; a decoder that nested any two alike
/// would read garbage headers and fail.
/// <para>
/// <b>Not covered:</b> a COC giving one component fewer levels under a resolution-major order.
/// opj_compress has no switch that writes a per-component level count, so there is no fixture;
/// the skip-a-missing-resolution step is shared by every nesting (<c>Tier2.Visit</c>).
/// </para>
/// <para>
/// <b>Mutation check</b> (deliberate bugs in <c>Tier2.ReadPackets</c>, one at a time, restored
/// after each): RLCP with l and c swapped, PCRL with c and r swapped, CPRL nested as PCRL, RPCL
/// nested as LRCP. Results, each run over this class alone with the source restored afterwards:
/// <list type="bullet">
/// <item>RLCP with l and c swapped: caught, 2 tests fail (the rlcp lossless and 9/7 cases only).</item>
/// <item>PCRL with c and r swapped: caught, 2 fail (the pcrl lossless and 9/7 cases only).</item>
/// <item>RPCL nested as LRCP: caught, 2 fail (the rpcl cases).</item>
/// <item>CPRL nested as PCRL: NOT run, because it is an equivalent mutant. With maximal precincts
/// the position loop has one step, so (c, p, r, l) and (p, c, r, l) visit the packets in the
/// same sequence and no decoder output can differ. It becomes observable only with custom
/// precincts, which are still refused. Instead CPRL with c and r swapped (that is RPCL) was
/// run: caught, 2 fail (the cprl cases).</item>
/// </list>
/// Each mutation fails only its own order's cases, so the four orders are told apart from one
/// another by the fixtures and not merely from LRCP.
/// </para>
/// </summary>
public class Jpeg2000ProgressionOrderTests
{
    private const int PeakTolerance = 1;
    private const double DifferingShareTolerance = 0.01;

    private static readonly (string Tag, ProgressionOrder Order)[] Orders =
    [
        ("rlcp", ProgressionOrder.Rlcp), ("rpcl", ProgressionOrder.Rpcl),
        ("pcrl", ProgressionOrder.Pcrl), ("cprl", ProgressionOrder.Cprl),
    ];

    public static TheoryData<string> Tags
    {
        get
        {
            var data = new TheoryData<string>();
            foreach (var (tag, _) in Orders) data.Add(tag);
            return data;
        }
    }

    private static string Dir(string sub) => Path.Combine(AppContext.BaseDirectory, "Fixtures", sub);

    private static ProgressionOrder OrderOf(string tag) => Orders.First(o => o.Tag == tag).Order;

    [Theory]
    [MemberData(nameof(Tags))]
    public void EveryFixture_DeclaresItsOrder_WithSeveralLayers(string tag)
    {
        var lossless = CodestreamReader.Read(File.ReadAllBytes(Path.Combine(Dir("jpeg2000"), $"rgb-{tag}-layers3.j2k")));
        var lossy = CodestreamReader.Read(File.ReadAllBytes(Path.Combine(Dir("jpeg2000-lossy"), $"lossy97-rgb-{tag}-layers3.j2k")));

        foreach (var header in new[] { lossless, lossy })
        {
            header.Progression.ShouldBe(OrderOf(tag));
            header.Layers.ShouldBeGreaterThan(1);
            header.Siz.Components.Length.ShouldBe(3);
            header.MultipleComponentTransform.ShouldBeTrue();
        }

        foreach (var coding in lossless.ComponentCoding) coding.Transform.ShouldBe(WaveletTransform.Reversible53);
        foreach (var coding in lossy.ComponentCoding) coding.Transform.ShouldBe(WaveletTransform.Irreversible97);
    }

    [Theory]
    [MemberData(nameof(Tags))]
    public void Lossless53_DecodesToItsSourceRasterExactly(string tag)
    {
        var name = $"rgb-{tag}-layers3";
        var expected = Pnm.Read(Path.Combine(Dir("jpeg2000"), name + ".ppm"));
        var decoded = Jpeg2000Decoder.Decode(File.ReadAllBytes(Path.Combine(Dir("jpeg2000"), name + ".j2k")));

        decoded.Width.ShouldBe(expected.Width);
        decoded.Height.ShouldBe(expected.Height);
        decoded.Samples.ShouldBe(expected.Samples);
    }

    [Theory]
    [MemberData(nameof(Tags))]
    public void Irreversible97_IsWithinToleranceOfOpenJpeg(string tag)
    {
        OpenJpegOracle.RequireOrSkip();

        var bytes = File.ReadAllBytes(Path.Combine(Dir("jpeg2000-lossy"), $"lossy97-rgb-{tag}-layers3.j2k"));
        var decoded = Jpeg2000Decoder.Decode(bytes);
        var expected = OpenJpegOracle.Decode(bytes, ".ppm");

        decoded.Samples.Length.ShouldBe(expected.Samples.Length);
        var peak = 0;
        var differing = 0;
        for (var i = 0; i < expected.Samples.Length; i++)
        {
            var difference = Math.Abs(decoded.Samples[i] - expected.Samples[i]);
            peak = Math.Max(peak, difference);
            if (difference != 0) differing++;
        }

        peak.ShouldBeLessThanOrEqualTo(PeakTolerance);
        ((double)differing / expected.Samples.Length).ShouldBeLessThanOrEqualTo(DifferingShareTolerance);
    }
}
