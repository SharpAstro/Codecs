using System.Text;
using Shouldly;

namespace SharpAstro.Codecs.Tests;

/// <summary>
/// One decoded image's samples (or bytes) against another's, saying how many differ and where the first few are.
/// Shouldly's <c>ShouldBe</c> on an array writes both arrays whole, and their difference, into the failure message,
/// at any length: one failing assertion on the Internet Archive page (819 x 1359 x 3 samples) is tens of MB of text,
/// which the test host, vstest.console and <c>dotnet test</c> each hold. Measured on a 4-core machine, a mutation run
/// whose bug broke the 9/7 RGB path took vstest.console to 4.0 GB and the test host to 2.5 GB, where every bug that left
/// the large images alone stayed under 210 MB; with the full-size scan in the fixture walks it was ten times the text.
/// </summary>
internal static class SampleAssertions
{
    private const int Shown = 8;

    internal static void ShouldEqualSamples<T>(this T[]? actual, T[]? expected, string? context = null)
        where T : struct, IEquatable<T>
    {
        if (expected is null)
        {
            actual.ShouldBeNull(context);
            return;
        }

        actual.ShouldNotBeNull(context);
        if (actual.AsSpan().SequenceEqual(expected)) return;

        var message = new StringBuilder();
        if (context is not null) message.Append(context).Append(": ");
        if (actual.Length != expected.Length) message.Append($"{actual.Length} samples where {expected.Length} were expected; ");
        var length = Math.Min(actual.Length, expected.Length);
        var differ = 0;
        for (var i = 0; i < length; i++)
        {
            if (actual[i].Equals(expected[i])) continue;
            if (differ < Shown) message.Append(differ == 0 ? "differs at " : ", ").Append($"[{i}] {actual[i]} not {expected[i]}");
            differ++;
        }

        message.Append($"; {differ:N0} of {length:N0} differ");
        throw new ShouldAssertException(message.ToString());
    }
}
