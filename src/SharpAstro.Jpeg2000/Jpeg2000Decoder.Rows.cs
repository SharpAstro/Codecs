using System;

namespace SharpAstro.Jpeg2000;

public static partial class Jpeg2000Decoder
{
    /// <summary>
    /// Everything <see cref="Jpeg2000RowReader.Open"/> can refuse, in the order a whole decode refuses it and with the
    /// same code: the JP2 boxes, the headers, the sample budget and tier-2 over the tile-part. No coded block is decoded and no sample array is allocated; of what grows with the image's
    /// area there is only the code-block bookkeeping.
    /// </summary>
    internal static RowSetup PrepareRows(ReadOnlyMemory<byte> data, int reduce)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(reduce);
        var codestream = data;
        Jp2Colour? colour = null;
        if (Jp2Reader.LooksLikeJp2(data.Span))
        {
            var layout = Jp2Reader.Read(data.Span);
            colour = layout.Colour;
            codestream = data.Slice(layout.CodestreamStart, layout.CodestreamLength);
        }

        var header = CodestreamReader.RequireSingleTile(CodestreamReader.Read(codestream.Span));
        reduce = CapReduce(header, reduce);
        var budget = NewBudget(header.Siz);
        var components = BuildComponents(header, reduce, budget, deferBandArrays: true);

        var part = header.TileParts[0];
        var tilePartData = codestream.Slice(part.Start, part.Length);
        Tier2.ReadPackets(header, components, tilePartData.Span);

        foreach (var tile in components)
        {
            ChargeDecodedPlane(budget, tile);
        }

        return new RowSetup(header, components, tilePartData, colour, !IsSycc(colour) && TakesRgba8(header));
    }

    /// <summary>What <see cref="PrepareRows"/> leaves for a row reader.</summary>
    /// <param name="CanReadRgba8">Whether <see cref="DecodeRgba8(ReadOnlySpan{byte}, int)"/> takes this image.</param>
    internal readonly record struct RowSetup(
        CodestreamHeader Header, TileComponent[] Components, ReadOnlyMemory<byte> TilePart, Jp2Colour? Colour,
        bool CanReadRgba8);
}
