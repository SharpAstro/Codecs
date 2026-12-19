namespace SharpAstro.Codecs.Tests;

/// <summary>
/// What a call allocates on this thread, read as the least of several runs of it. One reading is not a measurement of
/// the code: <c>ArrayPool&lt;T&gt;.Shared</c> trims its buckets on a gen 2 collection, and the tests run in parallel, so
/// a collection another test causes between the warm-up and the measured call makes that one call allocate again
/// what it rents. A bound on the difference of two single readings then fails by the pool's doing (measured: a clean
/// run of the JPEG 2000 tests on a 4-core machine came 8,024 bytes short of a bound with 4,096 bytes of slack, and the
/// same tests passed an hour before). A regression allocates on every call, so the least reading still sees it.
/// </summary>
internal static class AllocationReadings
{
    internal static long Least(Action call, int readings = 3)
    {
        var least = long.MaxValue;
        for (var i = 0; i < readings; i++)
        {
            var before = GC.GetAllocatedBytesForCurrentThread();
            call();
            least = Math.Min(least, GC.GetAllocatedBytesForCurrentThread() - before);
        }

        return least;
    }
}
