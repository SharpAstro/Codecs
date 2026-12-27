using System;
using System.Diagnostics;
using System.IO;
using System.Numerics;

namespace SharpAstro.Jpeg2000;

/// <summary>
/// A decoded JPEG 2000 image: unsigned samples for every component, with the
/// precision the codestream declared.
/// <para>
/// The components are whatever the codestream coded, after the inverse
/// multiple component transform when COD asked for one: so three components
/// coded with RCT or ICT come back as the three the encoder started from,
/// conventionally red, green and blue. What they mean is said by the JP2
/// <c>colr</c> box or the PDF image dictionary, not by the codestream, and this
/// type does not guess.
/// </para>
/// </summary>
/// <param name="Width">Samples across.</param>
/// <param name="Height">Samples down.</param>
/// <param name="BitDepth">Bits per sample, 1 to 16, the same for every component.</param>
/// <param name="Samples">
/// Row-major samples, the components of each pixel together
/// (<c>Samples[(y * Width + x) * Components + c]</c>), already DC-level-shifted and
/// clamped to the declared precision.
/// </param>
/// <param name="Components">Samples per pixel.</param>
public sealed record Jpeg2000Image(int Width, int Height, int BitDepth, ushort[] Samples, int Components = 1)
{
    /// <summary>
    /// The samples projected to 8 bits, for callers that just want to look at
    /// a one-component picture. A precision above 8 is shifted down, never
    /// rescaled, so the mapping stays exact and reversible for the common 8-bit
    /// case.
    /// </summary>
    /// <exception cref="InvalidOperationException">The image has more than one component; use <see cref="To8Bit"/>.</exception>
    public byte[] ToGray8()
    {
        if (Components != 1)
            throw new InvalidOperationException(
                $"This image has {Components} components, so it has no single grey plane. Use To8Bit for " +
                "every component, and decide from the container or the PDF what they mean.");

        return To8Bit();
    }

    /// <summary>
    /// Every component projected to 8 bits, interleaved as <see cref="Samples"/> is. A precision
    /// above 8 is shifted down, never rescaled, as in <see cref="ToGray8"/>.
    /// </summary>
    public byte[] To8Bit()
    {
        var shift = Math.Max(0, BitDepth - 8);
        var bytes = new byte[Samples.Length];
        for (var i = 0; i < Samples.Length; i++) bytes[i] = (byte)(Samples[i] >> shift);

        return bytes;
    }

    /// <summary>
    /// What the JP2 file's colour specification says the components mean, or null for a raw
    /// codestream, which says nothing about colour at all. See <see cref="Jp2Colour"/> for why
    /// this is reported rather than applied.
    /// </summary>
    public Jp2Colour? Colour { get; init; }
}

/// <summary>
/// What <see cref="Jpeg2000Decoder.ReadInfo"/> reads from a JPEG 2000 image's headers.
/// </summary>
/// <param name="Width">Samples across, at full resolution.</param>
/// <param name="Height">Samples down, at full resolution.</param>
/// <param name="Components">Components per pixel.</param>
/// <param name="BitDepth">Bits per sample of the first component; the decoder requires them all to match.</param>
/// <param name="DecompositionLevels">How many resolution levels a decode can leave out: the fewest of any component's.</param>
/// <param name="Colour">The JP2 colour specification, or null for a raw codestream.</param>
public sealed record Jpeg2000Info(
    int Width, int Height, int Components, int BitDepth, int DecompositionLevels, Jp2Colour? Colour)
{
    /// <summary>The image region on the reference grid, whose origin decides how a halving rounds.</summary>
    internal Rect Region { get; init; }

    /// <summary>
    /// The size <see cref="Jpeg2000Decoder.Decode(ReadOnlySpan{byte}, int)"/> produces at this
    /// reduction, clamped as it clamps: each level left out halves each side, rounding up on the
    /// reference grid (T.800 Equation B-14), so a caller can know what a decode will cost before it
    /// runs one.
    /// </summary>
    public (int Width, int Height) SizeAt(int reduce)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(reduce);
        reduce = Math.Min(reduce, DecompositionLevels);
        return (TileComponent.CeilDivPow2(Region.X1, reduce) - TileComponent.CeilDivPow2(Region.X0, reduce),
                TileComponent.CeilDivPow2(Region.Y1, reduce) - TileComponent.CeilDivPow2(Region.Y0, reduce));
    }
}

/// <summary>
/// A pure-managed JPEG 2000 decoder, clean-room from ITU-T T.800 (ISO/IEC
/// 15444-1, Part 1).
/// <para>
/// <b>What this decodes today.</b> A raw J2K codestream, or one in a JP2 file
/// with no palette, component mapping or channel definition, holding any number of
/// 1-to-16-bit unsigned components of one precision, in any number of tiles and tile-parts, at full
/// resolution, coded in any number of quality layers with maximal precincts and
/// any of the five progression orders (LRCP, RLCP, RPCL, PCRL, CPRL): losslessly with the reversible 5/3 wavelet, or lossily with
/// the irreversible 9/7 wavelet and scalar quantization, with or without the
/// matching component transform (RCT or ICT). That is rungs 1 and 2 of
/// <c>roadmap/jpx.md</c>, with quality layers brought forward from rung 3
/// because every <c>/JPXDecode</c> image measured in real PDFs has several.
/// Anything outside it raises <see cref="NotSupportedException"/> naming the
/// feature and the rung that owns it — never a plausible-looking wrong raster.
/// </para>
/// <para>
/// <b>Why there is no partial-credit mode.</b> JPEG 2000 has no early pipeline
/// stage that produces an image on its own: marker parsing, tier-2 packet
/// headers, tier-1 EBCOT, the inverse DWT and the DC level shift must all be
/// right before a single correct pixel exists. So the staging is by feature, not
/// by stage, and a codestream either falls inside the envelope or is refused at
/// the header.
/// </para>
/// </summary>
public static partial class Jpeg2000Decoder
{
    /// <summary>
    /// True when <paramref name="data"/> begins with a raw JPEG 2000 codestream
    /// (SOC followed by SIZ).
    /// </summary>
    public static bool IsCodestream(ReadOnlySpan<byte> data) => CodestreamReader.LooksLikeCodestream(data);

    /// <summary>
    /// True when <paramref name="data"/> begins with the JP2 file format's signature box
    /// (<c>00 00 00 0C 6A 50 20 20 0D 0A 87 0A</c>).
    /// </summary>
    public static bool IsJp2(ReadOnlySpan<byte> data) => Jp2Reader.LooksLikeJp2(data);

    /// <summary>
    /// Decodes a JPEG 2000 image: a raw codestream, or a JP2 file, whose colour specification
    /// comes back on <see cref="Jpeg2000Image.Colour"/>.
    /// </summary>
    /// <exception cref="InvalidDataException">The data is malformed, truncated or over the resource limits.</exception>
    /// <exception cref="NotSupportedException">It is well-formed but uses a feature this decoder does not implement.</exception>
    public static Jpeg2000Image Decode(ReadOnlySpan<byte> data) => Decode(data, reduce: 0);

    /// <summary>
    /// Decodes a JPEG 2000 image at reduced resolution: the <paramref name="reduce"/> finest
    /// resolution levels are left out, so each side is halved that many times, rounding up. This is
    /// rung 5 of the roadmap, and it is a decode of less, not a decode then a shrink: the levels left
    /// out are never entropy-decoded and never get coefficient storage, so a reduction of 2 does about
    /// a sixteenth of the full image's tier-1 and wavelet work. Their packet headers are still read,
    /// because in the codestream they sit between the packets that matter.
    /// <para>
    /// <paramref name="reduce"/> is clamped to the decomposition levels the codestream has (the
    /// fewest of any component's), so asking for more than there are gives the smallest image there
    /// is. The result's <see cref="Jpeg2000Image.Width"/> and <see cref="Jpeg2000Image.Height"/> say
    /// what was produced. <see cref="ReductionFor"/> picks a reduction for a wanted size. It is
    /// <c>opj_decompress</c>'s <c>-r</c>, and checked against it.
    /// </para>
    /// </summary>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="reduce"/> is negative.</exception>
    /// <exception cref="InvalidDataException">The data is malformed, truncated or over the resource limits.</exception>
    /// <exception cref="NotSupportedException">It is well-formed but uses a feature this decoder does not implement.</exception>
    public static Jpeg2000Image Decode(ReadOnlySpan<byte> data, int reduce) => Decode(data, reduce, scratch: null);

    /// <summary>
    /// As <see cref="Decode(ReadOnlySpan{byte}, int)"/>, taking its large arrays from <paramref name="scratch"/> and
    /// leaving them there for the next decode (see <see cref="Jpeg2000Scratch"/>). The samples are the same, byte for
    /// byte; null is the same as the overload without it.
    /// </summary>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="reduce"/> is negative.</exception>
    /// <exception cref="InvalidDataException">The data is malformed, truncated or over the resource limits.</exception>
    /// <exception cref="NotSupportedException">It is well-formed but uses a feature this decoder does not implement.</exception>
    /// <exception cref="InvalidOperationException">Another decode is using <paramref name="scratch"/>.</exception>
    public static Jpeg2000Image Decode(ReadOnlySpan<byte> data, int reduce, Jpeg2000Scratch? scratch)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(reduce);
        using var lease = new ScratchLease(scratch);
        if (!Jp2Reader.LooksLikeJp2(data)) return DecodeCodestream(data, reduce, kept: lease.Arrays);

        var layout = Jp2Reader.Read(data);
        return DecodeCodestream(data.Slice(layout.CodestreamStart, layout.CodestreamLength), reduce, kept: lease.Arrays) with
        {
            Colour = layout.Colour,
        };
    }

    /// <summary>
    /// What a JPEG 2000 image is, read from its headers without decoding a coded byte: its size,
    /// components, precision, how far it can be reduced, and its JP2 colour. Cheap enough to ask of
    /// every image before deciding whether, and how small, to decode it.
    /// </summary>
    /// <exception cref="InvalidDataException">The data is malformed or truncated.</exception>
    /// <exception cref="NotSupportedException">It uses a feature this decoder does not implement, so it would not decode either.</exception>
    public static Jpeg2000Info ReadInfo(ReadOnlySpan<byte> data)
    {
        var codestream = data;
        Jp2Colour? colour = null;
        if (Jp2Reader.LooksLikeJp2(data))
        {
            var layout = Jp2Reader.Read(data);
            codestream = data.Slice(layout.CodestreamStart, layout.CodestreamLength);
            colour = layout.Colour;
        }

        var header = CodestreamReader.Read(codestream);
        var siz = header.Siz;

        return new Jpeg2000Info(
            siz.Width, siz.Height, siz.Components.Length, siz.Components[0].BitDepth, header.MinimumDecompositionLevels,
            colour)
        {
            Region = new Rect(siz.X0, siz.Y0, siz.X1, siz.Y1),
        };
    }

    /// <summary>
    /// The largest reduction for <see cref="Decode(ReadOnlySpan{byte}, int)"/> that still leaves an
    /// image whose longer side is at least <paramref name="minLongEdge"/>: what a caller wants that
    /// will shrink the result to its own size, as a thumbnail does, and wants no less detail than
    /// that size can show.
    /// </summary>
    /// <param name="width">The full image's width.</param>
    /// <param name="height">The full image's height.</param>
    /// <param name="minLongEdge">The smallest long edge the decoded image may have.</param>
    public static int ReductionFor(int width, int height, int minLongEdge)
    {
        var edge = Math.Max(width, height);
        var reduce = 0;
        while (edge > 1 && (edge + 1) / 2 >= minLongEdge)
        {
            edge = (edge + 1) / 2;
            reduce++;
        }

        return reduce;
    }

    /// <summary>
    /// <see cref="Decode(ReadOnlySpan{byte}, int)"/> with a per-stage breakdown in <paramref name="stats"/>.
    /// The output is the public decode's, byte for byte: the same code runs, with a timestamp per stage.
    /// </summary>
    internal static Jpeg2000Image DecodeWithStats(ReadOnlySpan<byte> data, int reduce, Jpeg2000DecodeStats stats)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(reduce);
        var t0 = Stopwatch.GetTimestamp();
        var codestream = data;
        Jp2Colour? colour = null;
        var isJp2 = Jp2Reader.LooksLikeJp2(data);
        if (isJp2)
        {
            var layout = Jp2Reader.Read(data);
            codestream = data.Slice(layout.CodestreamStart, layout.CodestreamLength);
            colour = layout.Colour;
        }

        var image = DecodeCodestream(codestream, reduce, stats);
        stats.TotalMs = Jpeg2000DecodeStats.Ms(Stopwatch.GetTimestamp() - t0);
        return isJp2 ? image with { Colour = colour } : image;
    }

    private static Jpeg2000Image DecodeCodestream(
        ReadOnlySpan<byte> data, int reduce, Jpeg2000DecodeStats? stats = null, DecodeArrays? kept = null)
    {
        var tHeader = stats is null ? 0 : Stopwatch.GetTimestamp();
        var header = CodestreamReader.Read(data);
        CheckSampleOutput(header, reduce);
        if (header.Tiles.Length > 1) return DecodeTiledSamples(data, header, reduce, stats, tHeader, kept);

        var planes = DecodePlanes(data, header, reduce, stats, tHeader, deferIct: false, kept);

        var tConvert = stats is null ? 0 : Stopwatch.GetTimestamp();
        var result = LevelShift(planes.Integers, planes.Reals, planes.Bounds, planes.BitDepth);
        if (kept is not null) GiveBack(planes, kept);
        if (stats is not null)
        {
            stats.ConvertMs = Jpeg2000DecodeStats.Ms(Stopwatch.GetTimestamp() - tConvert);
            stats.OutputBytes = (long)result.Samples.Length * sizeof(ushort);
            stats.Note(stats.OutputBytes);
        }

        return result;
    }

    /// <summary>
    /// What the wavelet leaves: each component's samples at the decoded resolution, before the level shift. A 5/3
    /// component is in <see cref="Integers"/>, a 9/7 one in <see cref="Reals"/>, the other slot null.
    /// </summary>
    /// <param name="IctPending">The 9/7 colour transform is still to be applied (the RGBA8 path fuses it).</param>
    internal readonly record struct Planes(int[]?[] Integers, float[]?[] Reals, Rect Bounds, int BitDepth, bool IctPending);

    /// <summary>
    /// <paramref name="reduce"/> capped to what the image can be reduced by. A component can have its own number of
    /// decomposition levels (COC), and every component must come out the same size, so the reduction is capped by the
    /// one with the fewest.
    /// </summary>
    private static int CapReduce(CodestreamHeader header, int reduce) => Math.Min(reduce, header.MinimumDecompositionLevels);

    /// <summary>One decode's sample allowance, scaled to the declared image.</summary>
    private static Jpeg2000SampleBudget NewBudget(SizMarker siz) =>
        new(Jpeg2000Limits.BudgetFor(siz.Width, siz.Height, siz.Components.Length));

    /// <summary>Every component's geometry at <paramref name="reduce"/> levels down, charged to the budget.</summary>
    private static TileComponent[] BuildComponents(
        CodestreamHeader header, int reduce, Jpeg2000SampleBudget budget, bool deferBandArrays, Rect? tile = null)
    {
        var components = new TileComponent[header.Siz.Components.Length];
        for (var c = 0; c < components.Length; c++)
        {
            components[c] = TileComponent.Build(
                header, c, budget, header.ComponentCoding[c].ResolutionCount - reduce, deferBandArrays, tile);
        }

        return components;
    }

    /// <summary>The charge for a component's reconstructed samples, made as the component is reconstructed.</summary>
    private static void ChargeDecodedPlane(Jpeg2000SampleBudget budget, TileComponent tile)
    {
        var bounds = tile.Resolutions[tile.DecodedResolutions - 1].Bounds;
        budget.Charge(bounds.Width, bounds.Height);
    }

    /// <summary>The wavelet's planes of an image of one tile. See <see cref="DecodeTilePlanes"/>.</summary>
    /// <param name="kept">A <see cref="Jpeg2000Scratch"/>'s free lists, which outlive the decode; null for this decode's own.</param>
    private static Planes DecodePlanes(
        ReadOnlySpan<byte> data, CodestreamHeader header, int reduce, Jpeg2000DecodeStats? stats, long tHeader,
        bool deferIct, DecodeArrays? kept = null)
    {
        var tile = header.Tiles[0];
        var reduced = CapReduce(header, reduce);
        if (stats is not null) stats.HeaderMs = Jpeg2000DecodeStats.Ms(Stopwatch.GetTimestamp() - tHeader);
        return DecodeTilePlanes(data, header.ForTile(tile), tile, reduced, NewBudget(header.Siz), stats, deferIct, kept);
    }

    /// <summary>
    /// One tile from header to wavelet: tier-2 over its tile-parts, then each component's tier-1 and inverse wavelet,
    /// then the component transform (unless <paramref name="deferIct"/> and it is the 9/7 one, which the caller
    /// applies).
    /// </summary>
    /// <param name="header">The header as it holds for <paramref name="tileHeader"/>.</param>
    /// <param name="reduce">Already capped by <see cref="CapReduce"/> over every tile.</param>
    private static Planes DecodeTilePlanes(
        ReadOnlySpan<byte> data, CodestreamHeader header, TileHeader tileHeader, int reduce, Jpeg2000SampleBudget budget,
        Jpeg2000DecodeStats? stats, bool deferIct, DecodeArrays? kept)
    {
        var siz = header.Siz;

        // Cut 6: a component's band arrays and the wavelet's spare buffer are handed to the next component (see
        // DecodeArrays), so they are allocated once per decode, not once per component. With a scratch the lists are
        // its own and come in holding the last decodes' arrays, the planes included.
        var arrays = InverseWavelet.Level >= 6 ? kept ?? new DecodeArrays() : null;
        // Cut 7 (Codecs #127): no band arrays and no spare at all; see the plane per component below.
        var inPlace = InverseWavelet.Level >= 7;

        var tSetup = stats is null ? 0 : Stopwatch.GetTimestamp();
        var components = BuildComponents(header, reduce, budget, deferBandArrays: arrays is not null, tileHeader.Bounds);

        // Tier-2 first, over the whole tile: it discovers which code-blocks
        // carry data and where, without decoding any of it. The components'
        // packets are interleaved in the tile-parts, so it reads them all at once.
        var tTier2 = stats is null ? 0 : Stopwatch.GetTimestamp();
        if (stats is not null) stats.SetupMs += Jpeg2000DecodeStats.Ms(tTier2 - tSetup);
        Tier2.ReadPackets(header, components, data, tileHeader.Parts);
        if (stats is not null) stats.Tier2Ms += Jpeg2000DecodeStats.Ms(Stopwatch.GetTimestamp() - tTier2);

        // Then tier-1, block by block, and the inverse wavelet, component by
        // component: in integers for a 5/3 component, in floats for a 9/7 one.
        var integers = new int[components.Length][];
        var reals = new float[components.Length][];
        var blockState = new BlockState { TimeWrites = stats is not null };
        long tier1Ticks = 0, waveletTicks = 0;
        for (var c = 0; c < components.Length; c++)
        {
            var tile = components[c];
            float[]? realPlane = null;
            int[]? integerPlane = null;
            if (inPlace)
            {
                // Cut 7: one zeroed plane at the decoded resolution (tier-1 writes only the non-zero coefficients),
                // every decoded band a window into its Mallat quadrant, and the wavelet reconstructs inside it.
                var layout = MallatLayout.Build(tile, tile.DecodedResolutions);
                var area = checked(layout.Width * layout.Height);
                var free = arrays ?? throw new InvalidOperationException("JPEG 2000: the in-place reconstruction needs the decode's free lists.");
                if (tile.Irreversible) realPlane = free.Reals.Rent(area, zeroed: true);
                else integerPlane = free.Integers.Rent(area, zeroed: true);
                for (var r = 0; r < tile.DecodedResolutions; r++)
                {
                    var bands = tile.Resolutions[r].Bands;
                    for (var b = 0; b < bands.Length; b++)
                    {
                        var band = bands[b];
                        if (band.Irreversible) band.Values = realPlane ?? throw new InvalidOperationException("JPEG 2000: an irreversible band in a reversible tile-component.");
                        else band.Coefficients = integerPlane ?? throw new InvalidOperationException("JPEG 2000: a reversible band in an irreversible tile-component.");
                        band.Offset = layout.OffsetOf(r, b);
                        band.Stride = layout.Stride;
                    }
                }
            }
            else if (arrays is not null) TakeBandArrays(tile, arrays);

            var tBlocks = stats is null ? 0 : Stopwatch.GetTimestamp();
            for (var r = 0; r < tile.DecodedResolutions; r++)
            {
                foreach (var band in tile.Resolutions[r].Bands)
                {
                    foreach (var block in band.Blocks)
                    {
                        BlockDecoder.Decode(band, block, data, blockState);
                        if (stats is not null && block.PassCount > 0) stats.Blocks++;
                    }

                    if (stats is not null && !inPlace)
                    {
                        var bytes = (long)band.Coefficients.Length * sizeof(int) + (long)band.Values.Length * sizeof(float);
                        stats.BandArrayBytes += bytes;
                        if (bytes > 0) stats.Note(bytes);
                    }
                }
            }

            var tWavelet = stats is null ? 0 : Stopwatch.GetTimestamp();
            tier1Ticks += tWavelet - tBlocks;

            ChargeDecodedPlane(budget, tile);
            if (inPlace)
            {
                // The plane is the component's result; the bands' windows into it are dropped with the tile.
                if (realPlane is not null)
                {
                    InverseWavelet.ReconstructInPlaceIrreversible(tile, tile.DecodedResolutions, realPlane);
                    reals[c] = realPlane;
                }
                else if (integerPlane is not null)
                {
                    InverseWavelet.ReconstructInPlace(tile, tile.DecodedResolutions, integerPlane);
                    integers[c] = integerPlane;
                }
            }
            else
            {
                if (tile.Irreversible) reals[c] = InverseWavelet.ReconstructIrreversible(tile, tile.DecodedResolutions, arrays?.Reals);
                else integers[c] = InverseWavelet.Reconstruct(tile, tile.DecodedResolutions, arrays?.Integers);
                if (arrays is not null) GiveBackBandArrays(tile, arrays);
            }
            if (stats is not null)
            {
                waveletTicks += Stopwatch.GetTimestamp() - tWavelet;
                var bytes = ((long)(integers[c]?.Length ?? 0) + (reals[c]?.Length ?? 0)) * 4;
                stats.WaveletBufferBytes += bytes;
                stats.Note(bytes);
            }
        }

        if (stats is not null)
        {
            stats.WriteOutMs += Jpeg2000DecodeStats.Ms(blockState.WriteTicks);
            stats.Tier1PassesMs += Jpeg2000DecodeStats.Ms(tier1Ticks - blockState.WriteTicks);
            stats.WaveletMs += Jpeg2000DecodeStats.Ms(waveletTicks);
        }

        // G.1.2: the component transform comes between the wavelet and the
        // level shift. The reader has already checked that components 0 to 2
        // share one wavelet, which picks RCT for the 5/3 and ICT for the 9/7.
        var tTransform = stats is null ? 0 : Stopwatch.GetTimestamp();
        var ictPending = false;
        var first = components[0];
        var imageBounds = first.Resolutions[first.DecodedResolutions - 1].Bounds;
        if (header.MultipleComponentTransform)
        {
            // The image's samples only: a scratch's plane may be a little longer than the image.
            var pixels = checked((int)imageBounds.Area);
            if (!first.Irreversible) ComponentTransform.InverseRct(integers[0], integers[1], integers[2], pixels);
            else if (deferIct) ictPending = true;
            else ComponentTransform.InverseIct(reals[0], reals[1], reals[2], pixels);
        }

        if (stats is not null) stats.ComponentTransformMs += Jpeg2000DecodeStats.Ms(Stopwatch.GetTimestamp() - tTransform);
        return new Planes(integers, reals, imageBounds, siz.Components[0].BitDepth, ictPending);
    }

    /// <summary>The decoded subbands' arrays, zeroed (tier-1 writes only non-zero coefficients), from the decode's free list.</summary>
    private static void TakeBandArrays(TileComponent tile, DecodeArrays arrays)
    {
        for (var r = 0; r < tile.DecodedResolutions; r++)
        {
            foreach (var band in tile.Resolutions[r].Bands)
            {
                var area = checked((int)band.Bounds.Area);
                if (band.Irreversible) band.Values = arrays.Reals.Rent(area, zeroed: true);
                else band.Coefficients = arrays.Integers.Rent(area, zeroed: true);
                band.Offset = 0;
                band.Stride = band.Bounds.Width;
            }
        }
    }

    /// <summary>
    /// After the planes have been written out (as RGBA or as samples): they go back to a scratch's lists for its next
    /// decode. Without a scratch they are simply dropped.
    /// </summary>
    private static void GiveBack(Planes planes, DecodeArrays kept)
    {
        foreach (var plane in planes.Integers)
        {
            if (plane is not null) kept.Integers.Return(plane);
        }

        foreach (var plane in planes.Reals)
        {
            if (plane is not null) kept.Reals.Return(plane);
        }
    }

    /// <summary>After the wavelet has read them: the subbands' arrays go back for the next component.</summary>
    private static void GiveBackBandArrays(TileComponent tile, DecodeArrays arrays)
    {
        for (var r = 0; r < tile.DecodedResolutions; r++)
        {
            foreach (var band in tile.Resolutions[r].Bands)
            {
                arrays.Reals.Return(band.Values);
                arrays.Integers.Return(band.Coefficients);
                band.Values = [];
                band.Coefficients = [];
                band.Offset = 0;
                band.Stride = band.Bounds.Width;
            }
        }
    }

    /// <summary>
    /// T.800 G.1.2: undo the DC level shift the encoder applied to make an
    /// unsigned component signed, then clamp to the declared precision, and
    /// interleave the components into one sample per component per pixel.
    /// <para>
    /// The clamp is not belt-and-braces. A lossless codestream reconstructs
    /// exactly and needs none, but a truncated or hostile one can produce
    /// coefficients outside the range the component claims, and writing those
    /// into a <see cref="ushort"/> unchecked would wrap a bright sample to a
    /// dark one.
    /// </para>
    /// <para>
    /// A 9/7 component arrives in floats and is rounded here, to nearest with
    /// ties to even, which is the one rounding of the irreversible path: the
    /// wavelet and ICT both work on unrounded values.
    /// </para>
    /// </summary>
    /// <param name="integers">Each reversible component's samples, null for an irreversible one.</param>
    /// <param name="reals">Each irreversible component's samples, null for a reversible one.</param>
    internal static Jpeg2000Image LevelShift(int[]?[] integers, float[]?[] reals, Rect bounds, int bitDepth)
    {
        var count = integers.Length;
        // A plane may be longer than the image (a scratch's array of a size a little larger, Jpeg2000Scratch): only
        // its first width x height samples are the image's.
        var pixels = checked((int)((long)bounds.Width * bounds.Height));

        // Every slot is written below (each component writes its own slot of every pixel), so the
        // array need not be zeroed first when the cut is on.
        var length = checked((int)((long)bounds.Width * bounds.Height * count));
        var output = InverseWavelet.Level >= 5 ? GC.AllocateUninitializedArray<ushort>(length) : new ushort[length];
        LevelShiftInto(integers, reals, pixels, bitDepth, output);
        return new Jpeg2000Image(bounds.Width, bounds.Height, bitDepth, output, count);
    }

    /// <summary>
    /// <see cref="LevelShift"/> into a caller's span of <paramref name="pixels"/> times <c>integers.Length</c> samples,
    /// of the first <paramref name="pixels"/> samples of each plane.
    /// </summary>
    internal static void LevelShiftInto(int[]?[] integers, float[]?[] reals, int pixels, int bitDepth, Span<ushort> output)
    {
        var shift = 1 << (bitDepth - 1);
        var maximum = (1 << bitDepth) - 1;
        var count = integers.Length;
        for (var c = 0; c < count; c++)
        {
            if (integers[c] is { } plane)
            {
                for (int i = 0, o = c; i < pixels; i++, o += count)
                {
                    output[o] = (ushort)PixelLevel.Level(plane[i], shift, maximum);
                }
            }
            else if (reals[c] is { } real)
            {
                if (InverseWavelet.Level >= 4) ConvertReal(real, output, c, count, shift, maximum, pixels);
                else ConvertRealScalar(real, output, c, count, shift, maximum, pixels);
            }
            else
            {
                throw new InvalidOperationException($"JPEG 2000: component {c} has neither integer nor real samples.");
            }
        }
    }

    /// <summary>The reference rounding, shift and clamp of one 9/7 component into its slots of the interleaved output.</summary>
    /// <param name="samples">How many of <paramref name="real"/>'s values are the image's; all of them when negative.</param>
    internal static void ConvertRealScalar(
        float[] real, Span<ushort> output, int component, int components, int shift, int maximum, int samples = -1)
    {
        var n = samples < 0 ? real.Length : samples;
        for (int i = 0, o = component; i < n; i++, o += components)
        {
            // Clamped as a float, so a value no int can hold still lands on a rail.
            output[o] = (ushort)Math.Clamp(MathF.Round(real[i]) + shift, 0f, maximum);
        }
    }

    /// <summary>
    /// <see cref="ConvertRealScalar"/> a block of samples at a time (cut 4): the round (to nearest, ties to
    /// even, which is what <see cref="MathF.Round(float)"/> does), the shift and the clamp run over vectors
    /// and the narrowed results are then dealt out to the component's slots, since there is no portable
    /// interleaved store. The operations on each sample are the scalar form's, so the output is the same.
    /// </summary>
    /// <param name="samples">How many of <paramref name="real"/>'s values are the image's; all of them when negative.</param>
    internal static void ConvertReal(
        float[] real, Span<ushort> output, int component, int components, int shift, int maximum, int samples = -1)
    {
        var n = samples < 0 ? real.Length : samples;
        const int block = 256;
        if (!Vector.IsHardwareAccelerated)
        {
            ConvertRealScalar(real, output, component, components, shift, maximum, n);
            return;
        }

        Span<ushort> narrowed = stackalloc ushort[block];
        var shiftVector = new Vector<float>(shift);
        var upper = new Vector<float>(maximum);
        var width = Vector<float>.Count;

        var i = 0;
        var o = component;
        for (; i <= n - block; i += block)
        {
            for (var k = 0; k < block; k += 2 * width)
            {
                var first = Vector.ConvertToUInt32(Clamp(new Vector<float>(real, i + k)));
                var second = Vector.ConvertToUInt32(Clamp(new Vector<float>(real, i + k + width)));
                Vector.Narrow(first, second).CopyTo(narrowed[k..]);
            }

            for (var k = 0; k < block; k++, o += components) output[o] = narrowed[k];
        }

        for (; i < n; i++, o += components)
            output[o] = (ushort)PixelLevel.Level(real[i], shift, maximum);

        Vector<float> Clamp(Vector<float> samples) => PixelLevel.Level(samples, shiftVector, upper);
    }
}
