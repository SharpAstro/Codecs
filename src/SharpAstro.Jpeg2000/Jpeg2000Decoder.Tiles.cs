using System;
using System.Diagnostics;
using System.IO;

namespace SharpAstro.Jpeg2000;

/// <summary>
/// Images of more than one tile: one tile at a time, each decoded as an image of one tile is, converted by the same
/// pixel pass and copied into its place. A tile's planes go back to the decode's free lists for the next, so a decode
/// holds its output and one tile.
/// </summary>
public static partial class Jpeg2000Decoder
{
    /// <summary>One of the pixel passes: a tile's planes into its pixels, row-major, with no padding.</summary>
    private delegate void PixelPass<T>(Planes planes, Span<T> destination);

    /// <summary>
    /// Where a tile's first pixel lies in the image's row-major output, counted in the output's elements. A sample
    /// output can hold more than <see cref="int.MaxValue"/> bytes and still be one array, so a place in it is never
    /// counted in bytes.
    /// </summary>
    /// <param name="place">The tile at the reduction.</param>
    /// <param name="image">The image at the reduction.</param>
    internal static int TileOffset(Rect place, Rect image, int elementsPerPixel) =>
        checked((int)(((long)(place.Y0 - image.Y0) * image.Width + (place.X0 - image.X0)) * elementsPerPixel));

    /// <summary>A region of the reference grid at <paramref name="reduce"/> levels down (T.800 Equation B-14).</summary>
    internal static Rect AtReduction(Rect region, int reduce) => new(
        TileComponent.CeilDivPow2(region.X0, reduce), TileComponent.CeilDivPow2(region.Y0, reduce),
        TileComponent.CeilDivPow2(region.X1, reduce), TileComponent.CeilDivPow2(region.Y1, reduce));

    private static Rect ImageRegion(SizMarker siz) => new(siz.X0, siz.Y0, siz.X1, siz.Y1);

    /// <summary>
    /// The image's place at the reduction and the capped reduction, having refused an image too large for one plane a
    /// component, or one whose tiles declare more than <see cref="Jpeg2000Limits.MaxResolutions"/> resolution levels,
    /// before anything is allocated or built from those numbers.
    /// </summary>
    /// <exception cref="InvalidDataException">The image is over one of the two ceilings.</exception>
    private static (Rect Image, int Reduce) TiledImage(CodestreamHeader header, int reduce)
    {
        var region = ImageRegion(header.Siz);
        if (region.Area > Jpeg2000Limits.MaxTileComponentSamples)
            throw new InvalidDataException(
                $"JPEG 2000: an image of {region.Width}x{region.Height} is {region.Area:N0} samples a component, " +
                $"over the {Jpeg2000Limits.MaxTileComponentSamples:N0} ceiling.");

        long resolutions = 0;
        foreach (var tile in header.Tiles)
        {
            foreach (var coding in tile.ComponentCoding) resolutions += coding.ResolutionCount;
        }

        if (resolutions > Jpeg2000Limits.MaxResolutions)
            throw new InvalidDataException(
                $"JPEG 2000: the tiles declare {resolutions:N0} resolution levels, over the " +
                $"{Jpeg2000Limits.MaxResolutions:N0} ceiling.");

        var capped = CapReduce(header, reduce);
        return (AtReduction(region, capped), capped);
    }

    /// <summary>
    /// Refuses, before anything is decoded, an interleaved sample array longer than an array can be. An image over the
    /// per-component ceiling is left to be refused as that.
    /// </summary>
    private static void CheckSampleOutput(CodestreamHeader header, int reduce)
    {
        var area = AtReduction(ImageRegion(header.Siz), CapReduce(header, reduce)).Area;
        var samples = area * header.Siz.Components.Length;
        if (area <= Jpeg2000Limits.MaxTileComponentSamples && samples > Array.MaxLength)
            throw new InvalidDataException(
                $"JPEG 2000: the image's {samples:N0} samples do not fit in one array.");
    }

    /// <summary>Every tile's components share one wavelet, so a tile's planes are all integers or all floats.</summary>
    private static bool EachTileSharesAWavelet(CodestreamHeader header)
    {
        foreach (var tile in header.Tiles)
        {
            var transform = tile.ComponentCoding[0].Transform;
            foreach (var coding in tile.ComponentCoding)
            {
                if (coding.Transform != transform) return false;
            }
        }

        return true;
    }

    /// <summary>
    /// Every tile decoded and written by <paramref name="pass"/> into <paramref name="destination"/>, the image's pixels
    /// of <paramref name="elementsPerPixel"/> elements each. The component transform, the wavelet and a pending 9/7 transform are
    /// the tile's own. A tile with no sample at the reduction writes nothing.
    /// </summary>
    /// <param name="image">The image at the reduction, from <see cref="TiledImage"/>.</param>
    private static void DecodeTiles<T>(
        ReadOnlySpan<byte> data, CodestreamHeader header, int reduce, Rect image, int elementsPerPixel, PixelPass<T> pass,
        Span<T> destination, bool deferIct, Jpeg2000DecodeStats? stats = null, DecodeArrays? kept = null)
        where T : unmanaged
    {
        var budget = NewBudget(header.Siz);
        var arrays = kept ?? new DecodeArrays();

        long largest = 0;
        foreach (var tile in header.Tiles) largest = Math.Max(largest, AtReduction(tile.Bounds, reduce).Area);
        var buffer = GC.AllocateUninitializedArray<T>(checked((int)(largest * elementsPerPixel)));
        var stride = checked(image.Width * elementsPerPixel);

        foreach (var tile in header.Tiles)
        {
            var place = AtReduction(tile.Bounds, reduce);
            if (place.IsEmpty) continue;

            var planes = DecodeTilePlanes(data, header.ForTile(tile), tile, reduce, budget, stats, deferIct, arrays);

            var tConvert = stats is null ? 0 : Stopwatch.GetTimestamp();
            var row = place.Width * elementsPerPixel;
            var pixels = buffer.AsSpan(0, row * place.Height);
            pass(planes, pixels);
            var at = TileOffset(place, image, elementsPerPixel);
            for (var y = 0; y < place.Height; y++)
            {
                pixels.Slice(y * row, row).CopyTo(destination.Slice(at + y * stride, row));
            }

            GiveBack(planes, arrays);
            if (stats is not null) stats.ConvertMs += Jpeg2000DecodeStats.Ms(Stopwatch.GetTimestamp() - tConvert);
        }
    }

    /// <summary><see cref="DecodeCodestream"/> of more than one tile.</summary>
    private static Jpeg2000Image DecodeTiledSamples(
        ReadOnlySpan<byte> data, CodestreamHeader header, int reduce, Jpeg2000DecodeStats? stats, long tHeader,
        DecodeArrays? kept)
    {
        var (image, capped) = TiledImage(header, reduce);
        var components = header.Siz.Components.Length;
        var samples = new ushort[checked((int)(image.Area * components))];
        if (stats is not null) stats.HeaderMs = Jpeg2000DecodeStats.Ms(Stopwatch.GetTimestamp() - tHeader);

        DecodeTiles<ushort>(
            data, header, capped, image, components,
            static (planes, destination) => LevelShiftInto(
                planes.Integers, planes.Reals, checked((int)planes.Bounds.Area), planes.BitDepth, destination),
            samples, deferIct: false, stats, kept);

        if (stats is not null)
        {
            stats.OutputBytes = (long)samples.Length * sizeof(ushort);
            stats.Note(stats.OutputBytes);
        }

        return new Jpeg2000Image(image.Width, image.Height, header.Siz.Components[0].BitDepth, samples, components);
    }
}
