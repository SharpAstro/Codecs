using System.Globalization;
using System.Runtime.InteropServices;

namespace SharpAstro.Tiff;

/// <summary>
/// Writable stream wrapper that tracks the current byte offset
/// and provides seek-and-patch helpers for TIFF back-patching.
/// </summary>
internal sealed class TiffFileTarget : IAsyncDisposable
{
    private readonly Stream _stream;
    private readonly bool _ownsStream;
    private long _position;

    private TiffFileTarget(Stream stream, bool ownsStream)
    {
        _stream = stream;
        _ownsStream = ownsStream;
        _position = 0;
    }

    public static TiffFileTarget FromFile(string path) =>
        new(new FileStream(path, FileMode.Create, FileAccess.ReadWrite, FileShare.None, 4096, true), true);

    public static TiffFileTarget FromStream(Stream stream) =>
        new(stream, false);

    public long Position => _position;

    /// <summary>
    /// Refuses, before any of it is written, <paramref name="length"/> bytes that would end past what a
    /// 32-bit offset can address. The pad byte <see cref="AlignAsync"/> writes first counts. Everything the
    /// writer appends after the header passes here first, so none of its offsets can wrap around.
    /// </summary>
    public void ThrowIfPastLimit(long length, string what)
    {
        var end = _position + (_position & 1) + length;
        if (end <= uint.MaxValue) return;

        throw new InvalidOperationException(string.Create(CultureInfo.InvariantCulture,
            $"{what} of {length:N0} bytes would end at byte {end:N0}, past the 4 GiB (4,294,967,295 bytes) limit of a TIFF's 32-bit offsets. The pages added before are kept."));
    }

    public async ValueTask WriteAsync(ReadOnlyMemory<byte> data, CancellationToken ct = default)
    {
        _stream.Seek(_position, SeekOrigin.Begin);
        await _stream.WriteAsync(data, ct).ConfigureAwait(false);
        _position += data.Length;
    }

    public ValueTask WriteUInt16Async(ushort value, CancellationToken ct = default)
    {
        // Host byte order on purpose: TiffWriter declares the file's byte
        // order (II/MM) to match the host, so verbatim memory writes match
        // the on-disk format with no swap step. MemoryMarshal.Write writes
        // the raw memory of the value in native order.
        var buf = new byte[2];
        MemoryMarshal.Write(buf.AsSpan(), in value);
        return WriteAsync(buf, ct);
    }

    public ValueTask WriteUInt32Async(uint value, CancellationToken ct = default)
    {
        var buf = new byte[4];
        MemoryMarshal.Write(buf.AsSpan(), in value);
        return WriteAsync(buf, ct);
    }

    /// <summary>
    /// Seek to patchOffset, write a uint32, then return to the current end position.
    /// </summary>
    public Task PatchUInt32Async(long patchOffset, uint value, CancellationToken ct = default)
    {
        var buf = new byte[4];
        MemoryMarshal.Write(buf.AsSpan(), in value);
        return PatchAsync(patchOffset, buf, ct);
    }

    /// <summary>The same for a uint16.</summary>
    public Task PatchUInt16Async(long patchOffset, ushort value, CancellationToken ct = default)
    {
        var buf = new byte[2];
        MemoryMarshal.Write(buf.AsSpan(), in value);
        return PatchAsync(patchOffset, buf, ct);
    }

    private async Task PatchAsync(long patchOffset, byte[] buf, CancellationToken ct)
    {
        var saved = _position;
        _stream.Seek(patchOffset, SeekOrigin.Begin);
        await _stream.WriteAsync(buf, ct).ConfigureAwait(false);
        _position = saved;
    }

    /// <summary>Align to 2-byte word boundary.</summary>
    public async ValueTask AlignAsync(CancellationToken ct = default)
    {
        if ((_position & 1) != 0)
            await WriteAsync(new byte[1], ct).ConfigureAwait(false);
    }

    public async Task FlushAsync(CancellationToken ct = default)
    {
        await _stream.FlushAsync(ct).ConfigureAwait(false);
    }

    public async ValueTask DisposeAsync()
    {
        if (_ownsStream)
            await _stream.DisposeAsync().ConfigureAwait(false);
    }
}
