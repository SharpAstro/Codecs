using System;

namespace SharpAstro.Jpeg2000;

/// <summary>
/// Where each decoded subband of a tile-component sits in one plane at the decoded resolution: the
/// Mallat arrangement of a wavelet decomposition (the layout OpenJPEG reconstructs in place in).
/// <para>
/// The plane is the top decoded resolution: <see cref="Width"/> by <see cref="Height"/>, rows of
/// <see cref="Stride"/> (= the width). Level <c>r</c> occupies <c>[0, w_r) x [0, h_r)</c>; inside it the
/// level below (r-1, itself a Mallat arrangement) is at (0, 0), HL at (w_{r-1}, 0), LH at (0, h_{r-1})
/// and HH at (w_{r-1}, h_{r-1}); level 0's LL is at (0, 0). Resolution r's width is the number of
/// low-pass samples of resolution r+1, and the high-pass count is the rest, so the four quadrants of a
/// level tile it exactly on any origin, odd or even.
/// </para>
/// <para>
/// The in-place reconstruction (4.8) decodes through it: tier-1 writes each band into the quadrant it says, and the wavelet filters inside it. Levels a reduced decode leaves out
/// get no place.
/// </para>
/// </summary>
internal sealed class MallatLayout
{
    private readonly (int X, int Y)[][] _places;

    private MallatLayout(int width, int height, (int X, int Y)[][] places)
    {
        Width = width;
        Height = height;
        _places = places;
    }

    /// <summary>The plane's width: the top decoded resolution's.</summary>
    public int Width { get; }

    /// <summary>The plane's height.</summary>
    public int Height { get; }

    /// <summary>Samples from one row of the plane to the next.</summary>
    public int Stride => Width;

    /// <summary>The position in the plane of band <paramref name="band"/> (its index in <c>Resolution.Bands</c>) of resolution <paramref name="resolution"/>.</summary>
    public (int X, int Y) PlaceOf(int resolution, int band) => _places[resolution][band];

    /// <summary>The same position as an index into a plane of <see cref="Stride"/>-long rows.</summary>
    public int OffsetOf(int resolution, int band)
    {
        var (x, y) = _places[resolution][band];
        return y * Width + x;
    }

    /// <summary>
    /// Lays out the first <paramref name="resolutions"/> resolution levels of <paramref name="tile"/>.
    /// </summary>
    /// <exception cref="InvalidOperationException">A band does not fill its quadrant exactly.</exception>
    public static MallatLayout Build(TileComponent tile, int resolutions)
    {
        if (resolutions < 1 || resolutions > tile.Resolutions.Length)
            throw new ArgumentOutOfRangeException(nameof(resolutions));

        var places = new (int X, int Y)[resolutions][];

        var ll = tile.Resolutions[0].Bands[0];
        var bottom = tile.Resolutions[0].Bounds;
        Check(ll, 0, bottom.Width, bottom.Height);
        places[0] = [(0, 0)];

        for (var r = 1; r < resolutions; r++)
        {
            var below = tile.Resolutions[r - 1].Bounds;
            var level = tile.Resolutions[r].Bounds;
            var lowWidth = below.Width;
            var lowHeight = below.Height;
            var highWidth = level.Width - lowWidth;
            var highHeight = level.Height - lowHeight;

            var bands = tile.Resolutions[r].Bands;
            places[r] = new (int X, int Y)[bands.Length];
            for (var b = 0; b < bands.Length; b++)
            {
                var band = bands[b];
                switch (band.Kind)
                {
                    case BandKind.Hl:
                        Check(band, r, highWidth, lowHeight);
                        places[r][b] = (lowWidth, 0);
                        break;
                    case BandKind.Lh:
                        Check(band, r, lowWidth, highHeight);
                        places[r][b] = (0, lowHeight);
                        break;
                    case BandKind.Hh:
                        Check(band, r, highWidth, highHeight);
                        places[r][b] = (lowWidth, lowHeight);
                        break;
                    default:
                        throw new InvalidOperationException(
                            $"JPEG 2000: resolution {r} holds a {band.Kind} band, which has no quadrant above resolution 0.");
                }
            }
        }

        var top = tile.Resolutions[resolutions - 1].Bounds;
        return new MallatLayout(top.Width, top.Height, places);
    }

    private static void Check(Subband band, int resolution, int width, int height)
    {
        if (band.Bounds.Width != width || band.Bounds.Height != height)
        {
            throw new InvalidOperationException(
                $"JPEG 2000: the {band.Kind} band of resolution {resolution} is {band.Bounds.Width}x{band.Bounds.Height} " +
                $"but its quadrant in the Mallat layout is {width}x{height}.");
        }
    }
}
