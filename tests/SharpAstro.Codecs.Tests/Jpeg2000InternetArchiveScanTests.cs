using SharpAstro.Codecs;
using SharpAstro.Jpeg2000;
using Shouldly;

namespace SharpAstro.Codecs.Tests;

/// <summary>
/// The scan from Codecs #112: page 1 of an Internet Archive PDF (IA_addresssettingfo01miss, 1861,
/// public domain) whose JPXDecode streams are RLCP, one layer, ICT, 5 levels, 9/7, with a QCC.
/// The JP2 files are the streams as they stand in the PDF (<c>Oracle/jpeg2000/extract-ia-scan.py</c>).
/// Before the other progression orders were read these decoded to nothing. The expectation is
/// <c>opj_decompress</c>'s, run live, within the 9/7 tolerance measured in
/// <see cref="Jpeg2000IrreversibleTests"/>: every sample within 1, at most 1% differing.
/// </summary>
public class Jpeg2000InternetArchiveScanTests
{
    public static TheoryData<string> Scans => new()
    {
        "ia-addresssettingfo01miss-p1",
        "ia-addresssettingfo01miss-p1-large",
        "ia-addresssettingfo01miss-p1-crop512",
    };

    private static byte[] Scan(string name) =>
        File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "Fixtures", "jpeg2000-lossy", name + ".jp2"));

    [Theory]
    [MemberData(nameof(Scans))]
    public void TheHeader_SaysRlcp_WithIctAndAQcc(string name)
    {
        var bytes = Scan(name);
        var layout = Jp2Reader.Read(bytes);
        var codestream = bytes.AsSpan(layout.CodestreamStart, layout.CodestreamLength);
        var header = CodestreamReader.Read(codestream);

        header.Progression.ShouldBe(ProgressionOrder.Rlcp);
        header.MultipleComponentTransform.ShouldBeTrue();
        header.Siz.Components.Length.ShouldBe(3);
        header.UseSopMarkers.ShouldBeFalse();
        header.UseEphMarkers.ShouldBeFalse();
        foreach (var coding in header.ComponentCoding) coding.Transform.ShouldBe(WaveletTransform.Irreversible97);

        // The main header carries a QCC (0xFF5D).
        codestream.IndexOf(new byte[] { 0xFF, 0x5D }).ShouldBeGreaterThan(0);

        // The code-block size is the original's (64x64), whichever of the three this is.
        var original = Scan("ia-addresssettingfo01miss-p1-large");
        var originalLayout = Jp2Reader.Read(original);
        var originalHeader = CodestreamReader.Read(original.AsSpan(originalLayout.CodestreamStart, originalLayout.CodestreamLength));
        header.ComponentCoding[0].CodeBlockWidthExponent.ShouldBe(originalHeader.ComponentCoding[0].CodeBlockWidthExponent);
        header.ComponentCoding[0].CodeBlockHeightExponent.ShouldBe(originalHeader.ComponentCoding[0].CodeBlockHeightExponent);
    }

    [Theory]
    [MemberData(nameof(Scans))]
    public void Decodes_AndTheFacadeTakesIt(string name)
    {
        var bytes = Scan(name);
        var info = Jpeg2000Decoder.ReadInfo(bytes);
        var decoded = Jpeg2000Decoder.Decode(bytes);

        decoded.Width.ShouldBe(info.Width);
        decoded.Height.ShouldBe(info.Height);
        decoded.Samples.Length.ShouldBe(info.Width * info.Height * 3);

        ImageCodecs.TryDecode(bytes, out var image).ShouldBeTrue();
        image.Width.ShouldBe(info.Width);
        image.Height.ShouldBe(info.Height);
    }

    [Theory]
    [MemberData(nameof(Scans))]
    public void IsWithinToleranceOfOpenJpeg(string name)
    {
        OpenJpegOracle.RequireOrSkip();

        var bytes = Scan(name);
        var decoded = Jpeg2000Decoder.Decode(bytes);
        var expected = OpenJpegOracle.Decode(bytes, ".ppm");

        decoded.Samples.Length.ShouldBe(expected.Samples.Length);
        OpenJpegOracle.AssertWithinTolerance(decoded.Samples, expected.Samples);
    }
}
