using System;
using System.IO;
using System.Runtime.InteropServices;

namespace SharpAstro.Jpeg2000;

public static partial class Jpeg2000Decoder
{
    /// <summary>
    /// The wavelet's planes for the facade's raster (gray or RGB, not sYCC), with the 9/7 colour transform left for the
    /// pixel pass, or null when the image is not one the facade presents, decided from the header before anything is
    /// decoded. <paramref name="colour"/> is the JP2 colour box (null for a raw codestream).
    /// </summary>
    internal static Planes? PlanesForRaster(ReadOnlySpan<byte> data, int reduce, out Jp2Colour? colour)
    {
        var codestream = data;
        colour = null;
        if (Jp2Reader.LooksLikeJp2(data))
        {
            var layout = Jp2Reader.Read(data);
            codestream = data.Slice(layout.CodestreamStart, layout.CodestreamLength);
            colour = layout.Colour;
        }

        var header = CodestreamReader.ReadDecodable(codestream);
        if (!Jpeg2000ImageDecoder.Presentable(header.Siz.Components.Length, colour)) return null;
        return DecodePlanes(codestream, header, reduce, stats: null, tHeader: 0, deferIct: true);
    }

    /// <summary>
    /// The planes as the facade's raster pixels in one pass, each sample written once: UInt8 for depths up to 8, host-order
    /// UInt16 above, scaled to fill the format as <c>Jpeg2000ImageDecoder.ToRasterFromSamples</c> does, after
    /// <see cref="PixelLevel"/>'s round, shift and clamp (and, for a pending 9/7 colour transform, the same arithmetic as
    /// <see cref="ComponentTransform.InverseIct"/>). Only the image's samples are read, since a plane may be longer.
    /// </summary>
    internal static byte[] RasterPixels(Planes planes)
    {
        var components = planes.Integers.Length;
        var depth = planes.BitDepth;
        var shift = 1 << (depth - 1);
        var maximum = (1 << depth) - 1;
        var pixels = checked((int)planes.Bounds.Area);
        var wide = depth > 8;
        for (var c = 0; c < components; c++)
        {
            var length = planes.Integers[c]?.Length ?? planes.Reals[c]?.Length
                ?? throw new InvalidOperationException($"JPEG 2000: component {c} has neither integer nor real samples.");
            if (length < pixels) throw new InvalidDataException("JPEG 2000: a component's samples do not cover the image.");
        }

        var bytes = GC.AllocateUninitializedArray<byte>(checked(pixels * components * (wide ? 2 : 1)));

        if (!wide && depth == 8 && components == 1)
        {
            if (planes.Reals[0] is { } real) GrayBytes(real, shift, maximum, bytes);
            else if (planes.Integers[0] is { } integer) GrayBytes(integer, shift, maximum, bytes);
            return bytes;
        }

        var words = wide ? MemoryMarshal.Cast<byte, ushort>(bytes.AsSpan()) : default;
        // A local function cannot close over a Span, so the destinations are passed in.
        static void Put(Span<byte> bytes, Span<ushort> words, bool wide, int depth, int maximum, int slot, int level)
        {
            if (wide) words[slot] = (ushort)(depth == 16 ? level : (level * 65535L + maximum / 2) / maximum);
            else bytes[slot] = (byte)(depth == 8 ? level : (level * 255 + maximum / 2) / maximum);
        }

        if (planes.IctPending && planes.Reals is [{ } y0, { } y1, { } y2])
        {
            for (var i = 0; i < pixels; i++)
            {
                var (y, cb, cr) = (y0[i], y1[i], y2[i]);
                var red = y + ComponentTransform.CrToRed * cr;
                var green = y - ComponentTransform.CbToGreen * cb - ComponentTransform.CrToGreen * cr;
                var blue = y + ComponentTransform.CbToBlue * cb;
                Put(bytes, words, wide, depth, maximum, i * 3, PixelLevel.Level(red, shift, maximum));
                Put(bytes, words, wide, depth, maximum, i * 3 + 1, PixelLevel.Level(green, shift, maximum));
                Put(bytes, words, wide, depth, maximum, i * 3 + 2, PixelLevel.Level(blue, shift, maximum));
            }

            return bytes;
        }

        for (var c = 0; c < components; c++)
        {
            if (planes.Integers[c] is { } integer)
            {
                for (int i = 0, o = c; i < pixels; i++, o += components) Put(bytes, words, wide, depth, maximum, o, PixelLevel.Level(integer[i], shift, maximum));
            }
            else if (planes.Reals[c] is { } real)
            {
                for (int i = 0, o = c; i < pixels; i++, o += components) Put(bytes, words, wide, depth, maximum, o, PixelLevel.Level(real[i], shift, maximum));
            }
        }

        return bytes;
    }
}
