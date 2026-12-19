using System;
using System.Threading;

namespace SharpAstro.Jpeg2000;

/// <summary>
/// The large arrays of one decode, kept for the next. Hand the same scratch to every decode one thread runs
/// (<see cref="Jpeg2000Decoder.DecodeRgba8(ReadOnlySpan{byte}, int, Jpeg2000Scratch?)"/>,
/// <see cref="Jpeg2000Decoder.Decode(ReadOnlySpan{byte}, int, Jpeg2000Scratch?)"/>), and a decode of a size it has
/// decoded before takes its component planes (and, below Level 7, band arrays and a spare buffer) from here instead of allocating them.
/// <para>
/// Everything a decode allocates but does not return is scratch: an RGB image's three float planes (the bands are
/// windows into them and the wavelet reconstructs inside them, Codecs #127), about 12 bytes a pixel against the 4 of the
/// RGBA it returns (it was about 17 with separate band arrays and a spare). Each is a large
/// object heap array. A caller that decodes the same images again (a viewer decoding a page's picture at another size
/// as the zoom changes, then back; scanned pages that are all one size) allocated all of it each time; with a scratch
/// a repeat allocates about the RGBA alone.
/// </para>
/// <para>
/// An array serves a request of its length or up to a quarter shorter (every reader takes the image's own count of
/// samples, never the array's length), so the pixels are byte for byte the same, and images a few percent apart in size
/// (the pages of a scan) share one set of arrays. A decode the scratch has nothing for allocates as it would without
/// one, and its arrays are kept for next time. What the scratch keeps between decodes is at most <see cref="MaxRetainedBytes"/>, the
/// longest-held arrays dropped first; <see cref="RetainedBytes"/> says how much that is (count it in a memory budget),
/// and <see cref="Release"/> drops it all (when the work runs out, or memory is short).
/// </para>
/// <para>
/// One decode at a time: a decode that finds the scratch in use by another throws
/// <see cref="InvalidOperationException"/>. Give each thread its own. <see cref="Release"/> may be called from any
/// thread at any time; a decode that starts while it is emptying the scratch runs without it, as if none were given.
/// </para>
/// </summary>
public sealed class Jpeg2000Scratch
{
    private const int Free = 0, Decoding = 1, Releasing = 2;

    /// <summary><see cref="Free"/>, or held by a decode or by <see cref="Release"/>.</summary>
    private int _state;
    private int _releaseAsked;
    private long _retained;

    /// <param name="maxRetainedBytes">The most it keeps between decodes; zero keeps nothing.</param>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="maxRetainedBytes"/> is negative.</exception>
    public Jpeg2000Scratch(long maxRetainedBytes)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(maxRetainedBytes);
        MaxRetainedBytes = maxRetainedBytes;
    }

    /// <summary>The most it keeps between decodes, in bytes.</summary>
    public long MaxRetainedBytes { get; }

    /// <summary>
    /// What it keeps now, in bytes, as of the last decode's end or <see cref="Release"/>. While a decode runs this is
    /// what it held when the decode began: the decode takes from it, so the real figure is lower, never higher.
    /// </summary>
    public long RetainedBytes => Volatile.Read(ref _retained);

    /// <summary>The free lists a decode takes from and hands back to.</summary>
    internal DecodeArrays Arrays { get; } = new();

    /// <summary>
    /// Drops every array it keeps. When a decode is using it, the decode drops them as it ends instead, so this never
    /// waits.
    /// </summary>
    public void Release()
    {
        // Ask first, then try to take it. Leave hands it back, then looks at the ask. Whichever of the two comes
        // second sees the other's write, so an ask made while a decode ends is never lost.
        Interlocked.Exchange(ref _releaseAsked, 1);
        if (Interlocked.CompareExchange(ref _state, Releasing, Free) != Free) return;

        Interlocked.Exchange(ref _releaseAsked, 0);
        Arrays.Clear();
        Volatile.Write(ref _retained, 0);
        Interlocked.Exchange(ref _state, Free);
    }

    /// <summary>Takes the scratch for one decode: true when taken, false when <see cref="Release"/> is emptying it.</summary>
    /// <exception cref="InvalidOperationException">Another decode is using it.</exception>
    internal bool TryEnter()
    {
        var was = Interlocked.CompareExchange(ref _state, Decoding, Free);
        if (was == Decoding)
        {
            throw new InvalidOperationException(
                "A Jpeg2000Scratch serves one decode at a time, and another decode is using this one: give each thread its own.");
        }

        return was == Free;
    }

    /// <summary>Hands the scratch back after a decode: trimmed to its limit, or emptied if a release was asked meanwhile.</summary>
    internal void Leave()
    {
        if (Interlocked.Exchange(ref _releaseAsked, 0) == 1) Arrays.Clear();
        else Arrays.TrimTo(MaxRetainedBytes);

        Volatile.Write(ref _retained, Arrays.Bytes);
        Interlocked.Exchange(ref _state, Free);

        if (Volatile.Read(ref _releaseAsked) == 1) Release();
    }
}

/// <summary>A decode's hold on its <see cref="Jpeg2000Scratch"/>, if it has one: taken on construction, given back on dispose.</summary>
internal readonly struct ScratchLease : IDisposable
{
    private readonly Jpeg2000Scratch? _scratch;

    /// <exception cref="InvalidOperationException">Another decode is using <paramref name="scratch"/>.</exception>
    public ScratchLease(Jpeg2000Scratch? scratch) =>
        _scratch = scratch is not null && scratch.TryEnter() ? scratch : null;

    /// <summary>The scratch's free lists, or null when the decode has none (none given, or it was being released).</summary>
    public DecodeArrays? Arrays => _scratch?.Arrays;

    public void Dispose() => _scratch?.Leave();
}
