using System;
using System.Buffers.Binary;
using System.IO;

namespace SharpAstro.Jpeg2000;

/// <summary>
/// The enumerated colour spaces of a JP2 <c>colr</c> box (T.800 Table I.10). Part 1 defines these
/// three; any other number is kept as it was read, so a caller can see what it was and refuse it.
/// </summary>
public enum Jp2EnumeratedColourSpace
{
    /// <summary>sRGB (IEC 61966-2-1).</summary>
    Srgb = 16,

    /// <summary>Greyscale, with sRGB's transfer curve.</summary>
    Greyscale = 17,

    /// <summary>sYCC: YCbCr derived from sRGB, which still has to be converted to RGB to be shown.</summary>
    Sycc = 18,
}

/// <summary>
/// What a JP2 file's first <c>colr</c> box says the decoded components mean (T.800 I.5.3.3).
/// <para>
/// Reported, never applied. The codestream's own component transform is undone by the decoder,
/// because that is part of how the samples were coded; this is a statement about what the samples
/// then ARE, and the right response to it depends on the caller. A PDF reader in particular has its
/// own rule (ISO 32000-2 8.9.5, the image dictionary's <c>/ColorSpace</c>): when the dictionary
/// names a colour space, this specification is ignored, and only when it names none is this one
/// used. Only the caller holds the dictionary, so only the caller can apply that.
/// </para>
/// </summary>
/// <param name="Method">METH: 1 for an enumerated colour space, 2 for a restricted ICC profile.</param>
/// <param name="EnumeratedColourSpace">The EnumCS value when <paramref name="Method"/> is 1.</param>
/// <param name="IccProfile">The profile bytes when <paramref name="Method"/> is 2.</param>
public sealed record Jp2Colour(int Method, Jp2EnumeratedColourSpace? EnumeratedColourSpace, byte[]? IccProfile);

/// <summary>Where a JP2 file's codestream is, and what its header said about colour.</summary>
internal readonly record struct Jp2Layout(int CodestreamStart, int CodestreamLength, Jp2Colour? Colour);

/// <summary>
/// Reads the JP2 file format of T.800 Annex I far enough to find the codestream and its colour
/// specification: the signature and file type boxes, the header superbox with its image header and
/// colour boxes, and the contiguous codestream box. A JPX file (ISO/IEC 15444-2 Annex M, brand
/// <c>jpx </c> or <c>jpxb</c>) is read the same way when it holds one Part 1 picture; the JPX boxes that
/// compose a picture from several parts are refused, as a Part 2 codestream is by the codestream reader.
/// <para>
/// <b>The codestream header (<c>jpch</c>) and compositing layer header (<c>jplh</c>) boxes</b> describe one
/// codestream and one layer. A file with one of each in front of its only codestream, as some writers
/// put them even when they hold nothing, is that one picture, so they are passed over. What would change
/// the picture is refused: a box inside either that changes what the samples mean or composes several,
/// a second header box of either kind, and, once one was seen, another codestream or header box, a
/// fragment table or a composition box anywhere after the codestream.
/// </para>
/// <para>
/// <b>What is refused, and why each is a refusal rather than something skipped.</b> The palette
/// (<c>pclr</c>), component mapping (<c>cmap</c>) and channel definition (<c>cdef</c>) boxes each
/// change what the decoded components mean: a palette turns one component of indices into three of
/// colour, a mapping reorders them, a channel definition says one is alpha. A reader that skipped
/// them would hand back samples whose meaning it had silently got wrong, which is the failure this
/// decoder exists to avoid. None of the JP2 images found in real PDFs carries one.
/// </para>
/// <para>
/// The image header's own width, height and component count are not checked against the
/// codestream's. Where they disagree the codestream is what decodes, and refusing a file over the
/// header's mistake would refuse images other readers show.
/// </para>
/// </summary>
internal static class Jp2Reader
{
    /// <summary>The signature box, which must be the file's first twelve bytes (I.5.1).</summary>
    private static ReadOnlySpan<byte> Signature =>
        [0x00, 0x00, 0x00, 0x0C, 0x6A, 0x50, 0x20, 0x20, 0x0D, 0x0A, 0x87, 0x0A];

    private const uint FileType = 0x66747970;        // 'ftyp'
    private const uint Header = 0x6A703268;          // 'jp2h'
    private const uint ImageHeader = 0x69686472;     // 'ihdr'
    private const uint ColourSpecification = 0x636F6C72; // 'colr'
    private const uint Palette = 0x70636C72;         // 'pclr'
    private const uint ComponentMapping = 0x636D6170; // 'cmap'
    private const uint ChannelDefinition = 0x63646566; // 'cdef'
    private const uint Codestream = 0x6A703263;      // 'jp2c'
    private const uint CodestreamHeader = 0x6A706368; // 'jpch'
    private const uint LayerHeader = 0x6A706C68;     // 'jplh'
    private const uint FragmentTable = 0x6674626C;   // 'ftbl'
    private const uint Composition = 0x636F6D70;     // 'comp'

    // Part 2 (JPX) boxes that change what the file's picture is: a codestream split into fragments,
    // colour groups, opacity, codestream registration and a composition. A file with any of them is not
    // a single Part 1 picture.
    private static readonly (uint Type, string Name, string Meaning)[] JpxStructureBoxes =
    [
        (FragmentTable, "ftbl", "a fragment table (the codestream is stored in pieces)"),
        (0x63677270, "cgrp", "a colour group"),
        (0x6F706374, "opct", "an opacity box"),
        (0x63726567, "creg", "a codestream registration box"),
        (Composition, "comp", "a composition box"),
    ];

    // What, inside a jpch or a jplh, changes the picture: these say what the samples mean or how several
    // are combined. Everything else there (a label, a resolution) is metadata and skipped.
    private static readonly (uint Type, string Name, string Meaning)[] BoxesRefusedInsideAHeader =
    [
        (Palette, "pclr", "a palette box"),
        (ComponentMapping, "cmap", "a component mapping box"),
        (ChannelDefinition, "cdef", "a channel definition box"),
        (0x63677270, "cgrp", "a colour group"),
        (0x6F706374, "opct", "an opacity box"),
        (0x63726567, "creg", "a codestream registration box"),
    ];

    /// <summary>True when <paramref name="data"/> begins with the JP2 signature box.</summary>
    public static bool LooksLikeJp2(ReadOnlySpan<byte> data) =>
        data.Length >= Signature.Length && data[..Signature.Length].SequenceEqual(Signature);

    /// <summary>Finds the codestream and the colour specification.</summary>
    /// <exception cref="InvalidDataException">The box structure is malformed or has no codestream.</exception>
    /// <exception cref="NotSupportedException">A box changes the meaning of the components in a way not implemented.</exception>
    public static Jp2Layout Read(ReadOnlySpan<byte> data)
    {
        if (!LooksLikeJp2(data))
            throw new InvalidDataException("JPEG 2000: not a JP2 file — it does not begin with the signature box.");

        var offset = Signature.Length;
        var sawFileType = false;
        var sawHeader = false;
        var sawCodestreamHeader = false;
        var sawLayerHeader = false;
        Jp2Colour? colour = null;

        while (offset < data.Length)
        {
            var (type, bodyStart, bodyLength) = ReadBox(data, offset);
            var body = data.Slice(bodyStart, bodyLength);

            switch (type)
            {
                case FileType:
                    // I.5.2: the brand list must name 'jp2 ', or 'jpx ' / 'jpxb' (ISO/IEC 15444-2
                    // M.2.1). A JPX file is read when it is a Part 1 picture in JPX boxes: one
                    // contiguous codestream without Part 2 extensions, a colour method Part 1 defines,
                    // and none of the boxes that compose a picture from several (refused below; a
                    // codestream header and a layer header for that one codestream compose nothing).
                    if (!ListsBrand(body, "jp2 "u8) && !ListsBrand(body, "jpx "u8) && !ListsBrand(body, "jpxb"u8))
                        throw new NotSupportedException(
                            "JPEG 2000: the file type box lists neither the 'jp2 ' nor the 'jpx ' brand, so this " +
                            "is not a JP2 or JPX file.");
                    sawFileType = true;
                    break;

                case Header:
                    if (!sawFileType)
                        throw new InvalidDataException("JPEG 2000: the JP2 header box comes before the file type box.");
                    colour = ReadHeader(body);
                    sawHeader = true;
                    break;

                case Codestream:
                    if (!sawHeader)
                        throw new InvalidDataException("JPEG 2000: the codestream box comes before the JP2 header box.");

                    // The first codestream is the image (I.5.4). A file with a jpch or a jplh may describe
                    // several, so it is looked through for what would make this one only a part.
                    if (sawCodestreamHeader || sawLayerHeader)
                        RefuseAnotherPartAfter(data, bodyStart + bodyLength);
                    return new Jp2Layout(bodyStart, bodyLength, colour);

                case CodestreamHeader:
                    if (sawCodestreamHeader)
                        throw new NotSupportedException(
                            "JPEG 2000: the file has a second codestream header box ('jpch'), so more than one " +
                            "codestream, which this decoder does not read.");
                    sawCodestreamHeader = true;
                    ReadHeaderForOneCodestream(body, "jpch");
                    break;

                case LayerHeader:
                    if (sawLayerHeader)
                        throw new NotSupportedException(
                            "JPEG 2000: the file has a second compositing layer header box ('jplh'), so more " +
                            "than one layer, which this decoder does not read.");
                    sawLayerHeader = true;
                    ReadHeaderForOneCodestream(body, "jplh");
                    break;

                default:
                    foreach (var (jpxType, name, meaning) in JpxStructureBoxes)
                    {
                        if (type == jpxType)
                            throw new NotSupportedException(
                                $"JPEG 2000: the file has {meaning} ('{name}'), a JPX (Part 2) feature this decoder does not read.");
                    }
                    break;
            }

            // Every other top-level box (resolution, XML, UUID, IPR) is metadata about the image,
            // not part of decoding it, and is skipped.
            offset = bodyStart + bodyLength;
        }

        throw new InvalidDataException("JPEG 2000: the JP2 file has no contiguous codestream box.");
    }

    /// <summary>
    /// The inside of a <c>jpch</c> or <c>jplh</c>, one level down: a box that changes the picture is
    /// refused by name, everything else is skipped.
    /// </summary>
    private static void ReadHeaderForOneCodestream(ReadOnlySpan<byte> header, string container)
    {
        var offset = 0;
        while (offset < header.Length)
        {
            var (type, bodyStart, bodyLength) = ReadBox(header, offset);
            foreach (var (refused, name, meaning) in BoxesRefusedInsideAHeader)
            {
                if (type == refused)
                    throw new NotSupportedException(
                        $"JPEG 2000: the '{container}' box holds {meaning} ('{name}'), which changes the picture " +
                        "and is not implemented.");
            }

            offset = bodyStart + bodyLength;
        }
    }

    /// <summary>
    /// The boxes after the first codestream of a file that has a <c>jpch</c> or a <c>jplh</c>: another
    /// codestream or header box, a fragment table or a composition box says the first codestream is not
    /// the whole picture. Bytes that are not a whole box (the newline a PDF stream can leave) end the
    /// look and are no error.
    /// </summary>
    private static void RefuseAnotherPartAfter(ReadOnlySpan<byte> data, int offset)
    {
        while (TryReadBox(data, offset, out var type, out var bodyStart, out var bodyLength))
        {
            var name = type switch
            {
                Codestream => "jp2c",
                CodestreamHeader => "jpch",
                LayerHeader => "jplh",
                FragmentTable => "ftbl",
                Composition => "comp",
                _ => null,
            };
            if (name is not null)
                throw new NotSupportedException(
                    $"JPEG 2000: the file has a further '{name}' box after its first codestream, so that " +
                    "codestream is not the whole picture, which this decoder does not read.");

            offset = bodyStart + bodyLength;
        }
    }

    /// <summary>
    /// The header superbox: the image header first (I.5.3.1), then at least one colour
    /// specification, of which only the first counts (I.5.3.3).
    /// </summary>
    private static Jp2Colour? ReadHeader(ReadOnlySpan<byte> header)
    {
        Jp2Colour? colour = null;
        var offset = 0;
        var first = true;

        while (offset < header.Length)
        {
            var (type, bodyStart, bodyLength) = ReadBox(header, offset);
            var body = header.Slice(bodyStart, bodyLength);

            if (first && type != ImageHeader)
                throw new InvalidDataException("JPEG 2000: the JP2 header box does not begin with an image header box.");
            first = false;

            switch (type)
            {
                case ImageHeader:
                    // HEIGHT(4) WIDTH(4) NC(2) BPC(1) C(1) UnkC(1) IPR(1). C is the compression type,
                    // and 7 is the only value Part 1 defines: JPEG 2000 itself.
                    if (body.Length < 14)
                        throw new InvalidDataException("JPEG 2000: the image header box is too short.");
                    if (body[11] != 7)
                        throw new NotSupportedException(
                            $"JPEG 2000: the image header names compression type {body[11]}; only 7, JPEG 2000 " +
                            "itself, is defined by Part 1.");
                    break;

                case ColourSpecification:
                    colour ??= ReadColour(body);
                    break;

                case Palette:
                    throw new NotSupportedException(
                        "JPEG 2000: the JP2 file has a palette box (pclr), which turns a component of " +
                        "indices into colours. It is not implemented, and ignoring it would return the " +
                        "indices as if they were the picture.");

                case ComponentMapping:
                    throw new NotSupportedException(
                        "JPEG 2000: the JP2 file has a component mapping box (cmap), which is not implemented.");

                case ChannelDefinition:
                    throw new NotSupportedException(
                        "JPEG 2000: the JP2 file has a channel definition box (cdef), which can say a " +
                        "component is alpha or reorder the colour channels. It is not implemented.");
            }

            offset = bodyStart + bodyLength;
        }

        if (first) throw new InvalidDataException("JPEG 2000: the JP2 header box is empty.");
        return colour;
    }

    /// <summary>
    /// A colour specification box (I.5.3.3): METH(1) PREC(1) APPROX(1), then EnumCS(4) for an
    /// enumerated colour space, or the ICC profile for a restricted one.
    /// </summary>
    private static Jp2Colour ReadColour(ReadOnlySpan<byte> body)
    {
        if (body.Length < 3)
            throw new InvalidDataException("JPEG 2000: the colour specification box is too short.");

        var method = body[0];
        switch (method)
        {
            case 1:
                if (body.Length < 7)
                    throw new InvalidDataException("JPEG 2000: the colour specification box is too short for EnumCS.");
                return new Jp2Colour(method, (Jp2EnumeratedColourSpace)BinaryPrimitives.ReadUInt32BigEndian(body[3..]), null);

            case 2:
                return new Jp2Colour(method, null, body[3..].ToArray());

            default:
                // Part 2 adds methods for any ICC profile and vendor colour; Part 1 defines two.
                throw new NotSupportedException(
                    $"JPEG 2000: colour specification method {method} is not defined by Part 1 JP2.");
        }
    }

    private static bool ListsBrand(ReadOnlySpan<byte> body, ReadOnlySpan<byte> brand)
    {
        // BR(4) MinV(4), then the compatibility list CL, four bytes an entry.
        for (var i = 8; i + 4 <= body.Length; i += 4)
        {
            if (body.Slice(i, 4).SequenceEqual(brand))
                return true;
        }

        return false;
    }

    /// <summary>
    /// One box header (I.4): LBox(4) and TBox(4), then XLBox(8) when LBox is 1. An LBox of 0 means
    /// the box runs to the end of what contains it; any other value below 8 cannot hold even its
    /// own header.
    /// </summary>
    private static (uint Type, int BodyStart, int BodyLength) ReadBox(ReadOnlySpan<byte> data, int offset)
    {
        if (TryReadBox(data, offset, out var type, out var bodyStart, out var bodyLength))
            return (type, bodyStart, bodyLength);

        if (data.Length - offset < 8)
            throw new InvalidDataException("JPEG 2000: a JP2 box header runs past the end of the file.");
        if (BinaryPrimitives.ReadUInt32BigEndian(data[offset..]) == 1 && data.Length - offset < 16)
            throw new InvalidDataException("JPEG 2000: a JP2 box's extended length runs past the end of the file.");
        throw new InvalidDataException($"JPEG 2000: the JP2 box at offset {offset} declares a length which does not fit.");
    }

    /// <summary>The box at <paramref name="offset"/>, or false when the bytes there are not a whole one.</summary>
    private static bool TryReadBox(ReadOnlySpan<byte> data, int offset, out uint type, out int bodyStart, out int bodyLength)
    {
        type = 0;
        bodyStart = bodyLength = 0;
        if (data.Length - offset < 8)
            return false;

        long length = BinaryPrimitives.ReadUInt32BigEndian(data[offset..]);
        type = BinaryPrimitives.ReadUInt32BigEndian(data[(offset + 4)..]);
        var headerLength = 8;

        if (length == 1)
        {
            if (data.Length - offset < 16)
                return false;
            length = (long)BinaryPrimitives.ReadUInt64BigEndian(data[(offset + 8)..]);
            headerLength = 16;
        }
        else if (length == 0)
        {
            length = data.Length - offset;
        }

        // A negative length here is a 64-bit XLBox above long.MaxValue, which is as malformed as one
        // too short for its own header or longer than the file.
        if (length < headerLength || length > data.Length - offset)
            return false;

        bodyStart = offset + headerLength;
        bodyLength = (int)length - headerLength;
        return true;
    }
}
