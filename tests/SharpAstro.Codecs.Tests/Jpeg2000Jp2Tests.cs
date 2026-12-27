using System.Buffers.Binary;
using System.Text;
using SharpAstro.Jpeg2000;
using Shouldly;

namespace SharpAstro.Codecs.Tests;

/// <summary>
/// The JP2 file format (T.800 Annex I): enough of it to find the codestream and report the colour
/// specification, and to refuse the boxes that would change what the components mean.
/// <para>
/// Two fixtures come from opj_compress and decode exactly, like every lossless fixture. Everything
/// opj_compress does not write — an ICC profile, a palette, a channel definition, a box with a
/// 64-bit or run-to-the-end length, a malformed length — is built here around a committed
/// codestream, which is safe for this layer in a way it would not be for the codestream itself:
/// the boxes are a container with no coding in them, so a builder cannot agree with the reader by
/// sharing its mistakes about the coded data.
/// </para>
/// </summary>
public class Jpeg2000Jp2Tests
{
    private static string FixtureDirectory =>
        Path.Combine(AppContext.BaseDirectory, "Fixtures", "jpeg2000");

    private static byte[] Codestream(string name) =>
        File.ReadAllBytes(Path.Combine(FixtureDirectory, name + ".j2k"));

    /// <summary>OpenJPEG's own JP2 files decode exactly and say what colour they are.</summary>
    [Theory]
    [InlineData("jp2-rgb-struct64", Jp2EnumeratedColourSpace.Srgb)]
    [InlineData("jp2-gray-struct64", Jp2EnumeratedColourSpace.Greyscale)]
    public void OpenJpegJp2Files_DecodeExactlyAndReportTheirColour(string name, Jp2EnumeratedColourSpace colour)
    {
        var bytes = File.ReadAllBytes(Path.Combine(FixtureDirectory, name + ".jp2"));
        var expected = Pnm.Read(Jpeg2000FixtureTests.SourceRaster(name));

        Jpeg2000Decoder.IsJp2(bytes).ShouldBeTrue();
        Jpeg2000Decoder.IsCodestream(bytes).ShouldBeFalse();

        var decoded = Jpeg2000Decoder.Decode(bytes);
        decoded.Components.ShouldBe(expected.Components);
        decoded.Samples.ShouldEqualSamples(expected.Samples);
        decoded.Colour.ShouldNotBeNull();
        decoded.Colour.Method.ShouldBe(1);
        decoded.Colour.EnumeratedColourSpace.ShouldBe(colour);
    }

    /// <summary>A raw codestream carries no colour specification, and reports none.</summary>
    [Fact]
    public void ARawCodestream_ReportsNoColour()
    {
        Jpeg2000Decoder.Decode(Codestream("rgb-struct64")).Colour.ShouldBeNull();
    }

    /// <summary>
    /// The wrapper built here decodes as the codestream inside it, so the tests below that vary the
    /// boxes test the boxes and nothing else.
    /// </summary>
    [Fact]
    public void ABuiltWrapper_DecodesAsItsCodestream()
    {
        var codestream = Codestream("rgb-struct64");
        var wrapped = Jp2(Header(ImageHeader(), EnumeratedColour(16)), Box("jp2c", codestream));

        Jpeg2000Decoder.Decode(wrapped).Samples.ShouldEqualSamples(Jpeg2000Decoder.Decode(codestream).Samples);
    }

    /// <summary>A restricted ICC profile (method 2) comes back as its bytes, unread.</summary>
    [Fact]
    public void AnIccColourSpecification_IsReportedAsItsProfile()
    {
        byte[] profile = [1, 2, 3, 4, 5, 6, 7, 8];
        var wrapped = Jp2(
            Header(ImageHeader(), Box("colr", [2, 0, 0, .. profile])),
            Box("jp2c", Codestream("rgb-struct64")));

        var colour = Jpeg2000Decoder.Decode(wrapped).Colour;

        colour.ShouldNotBeNull();
        colour.Method.ShouldBe(2);
        colour.EnumeratedColourSpace.ShouldBeNull();
        colour.IccProfile.ShouldBe(profile);
    }

    /// <summary>Only the first colour specification counts (I.5.3.3); a reader ignores the rest.</summary>
    [Fact]
    public void OnlyTheFirstColourSpecification_Counts()
    {
        var wrapped = Jp2(
            Header(ImageHeader(), EnumeratedColour(18), EnumeratedColour(16)),
            Box("jp2c", Codestream("rgb-struct64")));

        Jpeg2000Decoder.Decode(wrapped).Colour!.EnumeratedColourSpace.ShouldBe(Jp2EnumeratedColourSpace.Sycc);
    }

    /// <summary>
    /// The three boxes that change what the components mean are refused by name. Skipped, each
    /// would hand back samples whose meaning had silently changed: palette indices as if they were
    /// colour, channels out of order, an alpha channel drawn as colour.
    /// </summary>
    [Theory]
    [InlineData("pclr", "palette")]
    [InlineData("cmap", "component mapping")]
    [InlineData("cdef", "channel definition")]
    public void BoxesThatChangeTheMeaningOfComponents_AreRefused(string type, string named)
    {
        var wrapped = Jp2(
            Header(ImageHeader(), EnumeratedColour(16), Box(type, [0, 0, 0, 0])),
            Box("jp2c", Codestream("rgb-struct64")));

        Should.Throw<NotSupportedException>(() => Jpeg2000Decoder.Decode(wrapped)).Message.ShouldContain(named);
    }

    /// <summary>
    /// A box may give its length in 64 bits (LBox = 1, XLBox after the type), or say 0 to run to
    /// the end of the file; both are ordinary for a codestream box, which is often last.
    /// </summary>
    [Fact]
    public void ACodestreamBox_MayUseALongOrAnOpenLength()
    {
        var codestream = Codestream("rgb-struct64");
        var expected = Jpeg2000Decoder.Decode(codestream).Samples;

        byte[] extended = [0, 0, 0, 1, .. "jp2c"u8, .. BigEndian64(16 + codestream.Length), .. codestream];
        Jpeg2000Decoder.Decode(Jp2(Header(ImageHeader(), EnumeratedColour(16)), extended))
            .Samples.ShouldEqualSamples(expected);

        byte[] open = [0, 0, 0, 0, .. "jp2c"u8, .. codestream];
        Jpeg2000Decoder.Decode(Jp2(Header(ImageHeader(), EnumeratedColour(16)), open))
            .Samples.ShouldEqualSamples(expected);
    }

    /// <summary>
    /// Malformed containers are malformed data: a box longer than the file, a box too short for its
    /// own header, a file with no codestream, a header box that does not start with an image
    /// header. Each must be <see cref="InvalidDataException"/>, never an index out of range.
    /// </summary>
    [Fact]
    public void MalformedContainers_AreInvalidData()
    {
        var codestream = Codestream("rgb-struct64");
        var header = Header(ImageHeader(), EnumeratedColour(16));

        byte[] tooLong = [.. BigEndian32(8 + codestream.Length + 1), .. "jp2c"u8, .. codestream];
        Should.Throw<InvalidDataException>(() => Jpeg2000Decoder.Decode(Jp2(header, tooLong)));

        byte[] tooShort = [0, 0, 0, 4, .. "jp2c"u8, .. codestream];
        Should.Throw<InvalidDataException>(() => Jpeg2000Decoder.Decode(Jp2(header, tooShort)));

        Should.Throw<InvalidDataException>(() => Jpeg2000Decoder.Decode(Jp2(header)));

        Should.Throw<InvalidDataException>(() =>
            Jpeg2000Decoder.Decode(Jp2(Header(EnumeratedColour(16), ImageHeader()), Box("jp2c", codestream))));

        var whole = Jp2(header, Box("jp2c", codestream));
        for (var keep = 12; keep < 80; keep += 7)
        {
            var truncated = whole[..keep];
            Should.Throw<InvalidDataException>(() => Jpeg2000Decoder.Decode(truncated));
        }
    }

    /// <summary>
    /// A file type box that lists neither the <c>jp2 </c> nor the <c>jpx </c> brand is neither a JP2 nor
    /// a JPX file (a Motion JPEG 2000 one, say), and is refused.
    /// </summary>
    [Fact]
    public void AFileWithNeitherBrand_IsRefused()
    {
        var bytes = Jp2(Header(ImageHeader(), EnumeratedColour(16)), Box("jp2c", Codestream("rgb-struct64")));

        // The file type box follows the 12-byte signature: LBox, TBox, BR, MinV, then CL, the
        // compatibility list, whose one entry here is the brand. Rename it.
        "mjp2"u8.CopyTo(bytes.AsSpan(12 + 16));

        Should.Throw<NotSupportedException>(() => Jpeg2000Decoder.Decode(bytes)).Message.ShouldContain("jpx ");
    }

    /// <summary>
    /// The JPX sample files (<c>jpx-*.jpx</c>, made from the JP2 fixtures by <c>make-jpx-fixtures.py</c>):
    /// brand <c>jpx </c>, a compatibility list of <c>jpx </c> and <c>jpxb</c> without <c>jp2 </c>, a reader
    /// requirements box, then the same header and codestream. A Part 1 picture in JPX boxes decodes
    /// exactly as its JP2 does (OpenJPEG's <c>opj_decompress</c> reads them too), through the facade as well.
    /// </summary>
    [Theory]
    [InlineData("jpx-rgb-struct64", "jp2-rgb-struct64", Jp2EnumeratedColourSpace.Srgb)]
    [InlineData("jpx-gray-struct64", "jp2-gray-struct64", Jp2EnumeratedColourSpace.Greyscale)]
    [InlineData("jpx-headers-rgb-struct64", "jp2-rgb-struct64", Jp2EnumeratedColourSpace.Srgb)]
    public void JpxSampleFiles_DecodeExactlyAsTheirJp2(string name, string jp2, Jp2EnumeratedColourSpace colour)
    {
        var bytes = File.ReadAllBytes(Path.Combine(FixtureDirectory, name + ".jpx"));
        var expected = Pnm.Read(Jpeg2000FixtureTests.SourceRaster(jp2));

        Jpeg2000Decoder.IsJp2(bytes).ShouldBeTrue();
        var decoded = Jpeg2000Decoder.Decode(bytes);
        decoded.Components.ShouldBe(expected.Components);
        decoded.Samples.ShouldEqualSamples(expected.Samples);
        decoded.Colour.ShouldNotBeNull();
        decoded.Colour.EnumeratedColourSpace.ShouldBe(colour);

        SharpAstro.Codecs.ImageCodecs.TryDecode(bytes, out var image).ShouldBeTrue();
        (image.Width, image.Height, image.Channels).ShouldBe((expected.Width, expected.Height, expected.Components));
    }

    /// <summary>
    /// The issue's file: an empty codestream header box and an empty compositing layer header box in front
    /// of the only codestream. It gives the samples and the colour of the file without them, through every
    /// way in: the decode, RGBA, the header read, the row reader and the facade.
    /// </summary>
    [Fact]
    public void EmptyJpxHeaderBoxes_ChangeNothing()
    {
        var codestream = Box("jp2c", Codestream("rgb-struct64"));
        var header = Header(ImageHeader(), EnumeratedColour(16));
        var plain = Jp2(header, codestream);
        var boxed = Jp2(header, Box("jpch", []), Box("jplh", []), codestream);

        var expected = Jpeg2000Decoder.Decode(plain);
        var decoded = Jpeg2000Decoder.Decode(boxed);
        decoded.Samples.ShouldEqualSamples(expected.Samples);
        decoded.Colour.ShouldNotBeNull().EnumeratedColourSpace.ShouldBe(Jp2EnumeratedColourSpace.Srgb);

        var rgba = Jpeg2000Decoder.DecodeRgba8(plain, 0).ShouldNotBeNull().Rgba;
        Jpeg2000Decoder.DecodeRgba8(boxed, 0).ShouldNotBeNull().Rgba.ShouldEqualSamples(rgba);

        var info = Jpeg2000Decoder.ReadInfo(boxed);
        var expectedInfo = Jpeg2000Decoder.ReadInfo(plain);
        (info.Width, info.Height, info.Components).ShouldBe((expectedInfo.Width, expectedInfo.Height, expectedInfo.Components));
        info.Colour.ShouldNotBeNull().EnumeratedColourSpace.ShouldBe(Jp2EnumeratedColourSpace.Srgb);

        using (var rows = Jpeg2000RowReader.Open(boxed))
        {
            var pixels = new byte[rows.Width * rows.Height * 4];
            rows.ReadRowsRgba8(pixels).ShouldBe(rows.Height);
            pixels.ShouldEqualSamples(rgba);
        }

        SharpAstro.Codecs.ImageCodecs.TryDecode(boxed, out var image).ShouldBeTrue();
        SharpAstro.Codecs.ImageCodecs.TryDecode(plain, out var other).ShouldBeTrue();
        image.Pixels.SequenceEqual(other.Pixels).ShouldBeTrue();
    }

    /// <summary>A box inside either header that only describes the picture (a label here) is skipped.</summary>
    [Theory]
    [InlineData("jpch")]
    [InlineData("jplh")]
    public void ALabelInsideAJpxHeaderBox_IsSkipped(string container)
    {
        var codestream = Codestream("rgb-struct64");
        var wrapped = Jp2(
            Header(ImageHeader(), EnumeratedColour(16)),
            Box(container, Box("lbl ", "layer"u8.ToArray())),
            Box("jp2c", codestream));

        Jpeg2000Decoder.Decode(wrapped).Samples.ShouldEqualSamples(Jpeg2000Decoder.Decode(codestream).Samples);
    }

    /// <summary>A box inside either header that changes the picture is refused by name, not passed over.</summary>
    [Theory]
    [InlineData("jpch", "pclr")]
    [InlineData("jpch", "cmap")]
    [InlineData("jpch", "cdef")]
    [InlineData("jpch", "cgrp")]
    [InlineData("jplh", "cdef")]
    [InlineData("jplh", "cgrp")]
    [InlineData("jplh", "opct")]
    [InlineData("jplh", "creg")]
    public void ABoxThatChangesThePicture_InsideAJpxHeaderBox_IsRefused(string container, string type)
    {
        var wrapped = Jp2(
            Header(ImageHeader(), EnumeratedColour(16)),
            Box(container, Box(type, [0, 0, 0, 0])),
            Box("jp2c", Codestream("rgb-struct64")));

        var message = Should.Throw<NotSupportedException>(() => Jpeg2000Decoder.Decode(wrapped)).Message;
        message.ShouldContain(type);
        message.ShouldContain(container);
    }

    /// <summary>Two codestream headers or two layer headers mean more than one codestream or layer.</summary>
    [Theory]
    [InlineData("jpch")]
    [InlineData("jplh")]
    public void ASecondJpxHeaderBox_IsRefused(string type)
    {
        var wrapped = Jp2(
            Header(ImageHeader(), EnumeratedColour(16)),
            Box(type, []),
            Box(type, []),
            Box("jp2c", Codestream("rgb-struct64")));

        Should.Throw<NotSupportedException>(() => Jpeg2000Decoder.Decode(wrapped)).Message.ShouldContain(type);
    }

    /// <summary>The boxes that compose a picture from parts stay refused at the top level.</summary>
    [Theory]
    [InlineData("ftbl")]
    [InlineData("cgrp")]
    [InlineData("opct")]
    [InlineData("creg")]
    [InlineData("comp")]
    public void AJpxStructureBox_IsRefused(string type)
    {
        var wrapped = Jp2(
            Header(ImageHeader(), EnumeratedColour(16)),
            Box(type, []),
            Box("jp2c", Codestream("rgb-struct64")));

        Should.Throw<NotSupportedException>(() => Jpeg2000Decoder.Decode(wrapped)).Message.ShouldContain(type);
    }

    /// <summary>
    /// With a header box in front, whatever says the first codestream is only a part of the picture is
    /// refused even when it comes after it, past other boxes.
    /// </summary>
    [Theory]
    [InlineData("jpch", "jp2c")]
    [InlineData("jplh", "jp2c")]
    [InlineData("jpch", "jpch")]
    [InlineData("jpch", "jplh")]
    [InlineData("jplh", "ftbl")]
    [InlineData("jplh", "comp")]
    public void WithAJpxHeaderBox_AFurtherPartAfterTheCodestream_IsRefused(string header, string further)
    {
        var codestream = Box("jp2c", Codestream("rgb-struct64"));
        var wrapped = Jp2(
            Header(ImageHeader(), EnumeratedColour(16)),
            Box(header, []),
            codestream,
            Box("xml ", [0]),
            further == "jp2c" ? codestream : Box(further, []));

        Should.Throw<NotSupportedException>(() => Jpeg2000Decoder.Decode(wrapped)).Message.ShouldContain(further);
    }

    /// <summary>
    /// What follows the codestream and is not a whole box (a newline a PDF stream leaves, a length that
    /// does not fit) ends the look and is no error.
    /// </summary>
    [Theory]
    [InlineData(new byte[] { 0x0A })]
    [InlineData(new byte[] { 0x0D, 0x0A })]
    [InlineData(new byte[] { 0, 0, 0, 99, 0x6A, 0x70, 0x32, 0x63, 1, 2 })]
    public void WithAJpxHeaderBox_TrailingBytesThatAreNoBox_AreNoError(byte[] tail)
    {
        var codestream = Codestream("rgb-struct64");
        var wrapped = Jp2(
            Header(ImageHeader(), EnumeratedColour(16)),
            Box("jpch", []),
            Box("jp2c", codestream),
            tail);

        Jpeg2000Decoder.Decode(wrapped).Samples.ShouldEqualSamples(Jpeg2000Decoder.Decode(codestream).Samples);
    }

    /// <summary>
    /// A file with neither header box is read as it always was: the first codestream is the image and
    /// nothing after it is looked at.
    /// </summary>
    [Fact]
    public void WithoutAJpxHeaderBox_NothingAfterTheCodestreamIsLookedAt()
    {
        var codestream = Codestream("rgb-struct64");
        var wrapped = Jp2(
            Header(ImageHeader(), EnumeratedColour(16)),
            Box("jp2c", codestream),
            Box("jp2c", codestream),
            Box("jpch", []));

        Jpeg2000Decoder.Decode(wrapped).Samples.ShouldEqualSamples(Jpeg2000Decoder.Decode(codestream).Samples);
    }

    /// <summary>
    /// Rsiz bit 15 says the codestream uses Part 2 extensions, whose markers this decoder does not know;
    /// it is refused instead of decoded past them (raw or boxed alike).
    /// </summary>
    [Fact]
    public void APart2Codestream_IsRefused()
    {
        var codestream = Codestream("rgb-struct64");
        // SOC (FF4F), SIZ (FF51), Lsiz(2), then Rsiz(2).
        codestream[6] |= 0x80;
        Should.Throw<NotSupportedException>(() => Jpeg2000Decoder.Decode(codestream)).Message.ShouldContain("Part 2");
    }

    private static byte[] Jp2(params byte[][] boxes)
    {
        byte[] signature = [0x00, 0x00, 0x00, 0x0C, 0x6A, 0x50, 0x20, 0x20, 0x0D, 0x0A, 0x87, 0x0A];
        var fileType = Box("ftyp", [.. "jp2 "u8, 0, 0, 0, 0, .. "jp2 "u8]);
        return [.. signature, .. fileType, .. boxes.SelectMany(b => b)];
    }

    private static byte[] Header(params byte[][] boxes) => Box("jp2h", [.. boxes.SelectMany(b => b)]);

    /// <summary>ihdr for the 64x64, three-component, 8-bit fixtures, compression type 7.</summary>
    private static byte[] ImageHeader() =>
        Box("ihdr", [.. BigEndian32(64), .. BigEndian32(64), 0, 3, 7, 7, 0, 0]);

    private static byte[] EnumeratedColour(int colourSpace) =>
        Box("colr", [1, 0, 0, .. BigEndian32(colourSpace)]);

    private static byte[] Box(string type, byte[] body) =>
        [.. BigEndian32(8 + body.Length), .. Encoding.ASCII.GetBytes(type), .. body];

    private static byte[] BigEndian32(int value)
    {
        var bytes = new byte[4];
        BinaryPrimitives.WriteInt32BigEndian(bytes, value);
        return bytes;
    }

    private static byte[] BigEndian64(long value)
    {
        var bytes = new byte[8];
        BinaryPrimitives.WriteInt64BigEndian(bytes, value);
        return bytes;
    }
}
