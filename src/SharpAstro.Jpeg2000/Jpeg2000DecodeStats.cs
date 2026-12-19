namespace SharpAstro.Jpeg2000;

/// <summary>
/// What one decode spent, stage by stage, and the sizes of the arrays that carry it. Filled by
/// <c>Jpeg2000Decoder.DecodeWithStats</c>; the public Decode passes none and pays nothing.
/// Times are Stopwatch ticks converted to milliseconds; stages are timed once per component (or per
/// tile-part), except tier-1's coefficient write-out, which is timed per code-block so that the
/// pass logic and the dequantisation can be told apart.
/// </summary>
internal sealed class Jpeg2000DecodeStats
{
    /// <summary>Marker parsing and JP2 boxes.</summary>
    public double HeaderMs;
    /// <summary>TileComponent.Build: geometry plus the coefficient/value array of every decoded band.</summary>
    public double SetupMs;
    /// <summary>Tier-2: packet headers and tag trees.</summary>
    public double Tier2Ms;
    /// <summary>Tier-1 EBCOT passes (MQ decoding, context logic), excluding the write-out.</summary>
    public double Tier1PassesMs;
    /// <summary>Tier-1 write-out: sign/magnitude to int, or dequantisation to float, into the band array.</summary>
    public double WriteOutMs;
    /// <summary>The inverse DWT, including its buffer allocation.</summary>
    public double WaveletMs;
    /// <summary>Inverse ICT or RCT.</summary>
    public double ComponentTransformMs;
    /// <summary>Level shift, rounding, clamp and interleave into the ushort output.</summary>
    public double ConvertMs;
    /// <summary>The whole decode.</summary>
    public double TotalMs;

    /// <summary>Code-blocks decoded (those with at least one pass).</summary>
    public int Blocks;
    /// <summary>Bytes of band coefficient/value arrays (int or float), all components; 0 at Level 7, where the bands are windows into the planes.</summary>
    public long BandArrayBytes;
    /// <summary>Bytes of the wavelet's result planes (one full-size int/float plane per component; below Level 7 the ping-pong partner is a quarter more).</summary>
    public long WaveletBufferBytes;
    /// <summary>Bytes of the interleaved ushort output.</summary>
    public long OutputBytes;
    /// <summary>The largest single array allocated (bytes).</summary>
    public long LargestArrayBytes;
    /// <summary>Number of arrays of 85,000 bytes or more (the large object heap's threshold).</summary>
    public int LohArrays;

    internal void Note(long bytes)
    {
        if (bytes > LargestArrayBytes) LargestArrayBytes = bytes;
        if (bytes >= 85_000) LohArrays++;
    }

    internal static double Ms(long ticks) => ticks * 1000.0 / System.Diagnostics.Stopwatch.Frequency;
}
