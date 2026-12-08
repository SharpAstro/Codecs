using BenchmarkDotNet.Attributes;
using SharpAstro.Jpeg2000;

namespace SharpAstro.Codecs.Benchmarks;

/// <summary>
/// Whole JPEG 2000 decodes through the public API on the Internet Archive scan and its 512x512 crop
/// (Codecs #114), at reduce 0, 1 and 2. Never a CI gate. BenchmarkDotNet fails while pilot worktrees
/// exist, so run it with <c>--inProcess --job short</c>.
/// </summary>
[MemoryDiagnoser]
public class Jpeg2000DecodeBenchmarks
{
    private byte[] _data = [];

    [Params("crop", "full")]
    public string Image { get; set; } = "crop";

    [Params(0, 1, 2)]
    public int Reduce { get; set; }

    [GlobalSetup]
    public void Setup() => _data = File.ReadAllBytes(Jpeg2000DecodeReport.PathOf(Image));

    [Benchmark]
    public Jpeg2000Image Decode() => Jpeg2000Decoder.Decode(_data, Reduce);
}
