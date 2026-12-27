using System;

namespace SharpAstro.Jpeg2000;

public static partial class Jpeg2000Decoder
{
    /// <summary>
    /// Everything <see cref="Jpeg2000RowReader.Open"/> can refuse, in the order a whole decode refuses it and with the
    /// same code: the JP2 boxes, the headers, the image's ceilings, the sample budget and tier-2 over each tile's parts.
    /// No coded block is decoded and no sample array is allocated. Of an image of more than one tile, each tile's
    /// geometry and code-block bookkeeping is dropped before the next tile's is built, since with small tiles all of
    /// them together are as large as the image; the reader builds them again a row of tiles at a time.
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

        var header = CodestreamReader.Read(codestream.Span);
        CheckSampleOutput(header, reduce);
        var tiled = header.Tiles.Length > 1;
        reduce = tiled ? TiledImage(header, reduce).Reduce : CapReduce(header, reduce);
        var budget = NewBudget(header.Siz);

        TileComponent[]? onlyTile = null;
        foreach (var tile in header.Tiles)
        {
            // As DecodeTiles: a tile with no sample at the reduction is not read.
            if (tiled && AtReduction(tile.Bounds, reduce).IsEmpty) continue;

            var components = PrepareTile(codestream.Span, header, tile, reduce, budget);
            foreach (var component in components) ChargeDecodedPlane(budget, component);
            if (!tiled) onlyTile = components;
        }

        return new RowSetup(
            header, reduce, AtReduction(ImageRegion(header.Siz), reduce), codestream, onlyTile, colour,
            !IsSycc(colour) && TakesRgba8(header));
    }

    /// <summary>
    /// One tile's geometry at <paramref name="reduce"/> levels down, charged to <paramref name="budget"/>, with its
    /// packet headers read: each code-block's byte ranges are offsets into <paramref name="codestream"/>.
    /// </summary>
    internal static TileComponent[] PrepareTile(
        ReadOnlySpan<byte> codestream, CodestreamHeader header, TileHeader tile, int reduce, Jpeg2000SampleBudget budget)
    {
        var tileHeader = header.ForTile(tile);
        var components = BuildComponents(tileHeader, reduce, budget, deferBandArrays: true, tile.Bounds);
        Tier2.ReadPackets(tileHeader, components, codestream, tile.Parts);
        return components;
    }

    /// <summary>What <see cref="PrepareRows"/> leaves for a row reader.</summary>
    /// <param name="Reduce">The reduction, capped to what the image can be reduced by.</param>
    /// <param name="Image">The image at the reduction.</param>
    /// <param name="Codestream">The codestream, which the tiles' parts and the code-blocks' byte ranges lie in.</param>
    /// <param name="OnlyTile">The geometry of an image of one tile, null for more than one.</param>
    /// <param name="CanReadRgba8">Whether <see cref="DecodeRgba8(ReadOnlySpan{byte}, int)"/> takes this image.</param>
    internal readonly record struct RowSetup(
        CodestreamHeader Header, int Reduce, Rect Image, ReadOnlyMemory<byte> Codestream, TileComponent[]? OnlyTile,
        Jp2Colour? Colour, bool CanReadRgba8);
}
