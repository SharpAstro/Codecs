using System.Text;
using SharpAstro.Svg;
using Shouldly;

namespace SharpAstro.Codecs.Tests;

/// <summary>
/// <see cref="SvgReadCounts"/> is what lets the limit tests bound the work of a read instead of its time. These pin the
/// numbers on documents small enough to count by hand.
/// </summary>
public class SvgReadCountsTests
{
    private static SvgReadCounts Count(string body, SvgReadOptions? options = null)
    {
        var counts = new SvgReadCounts();
        SvgReader.Parse(SvgTestSupport.Wrap(body), options, counts);
        return counts;
    }

    /// <summary>Level 0 is a group holding a rect; every level above is a group that uses the one below twice.</summary>
    private static string Doubling(int levels)
    {
        var body = new StringBuilder("<defs><g id=\"l0\"><rect width=\"1\" height=\"1\"/></g>");
        for (int i = 1; i <= levels; i++)
        {
            body.Append($"<g id=\"l{i}\"><use href=\"#l{i - 1}\"/><use href=\"#l{i - 1}\" x=\"1\"/></g>");
        }
        return body.Append($"</defs><use href=\"#l{levels}\"/>").ToString();
    }

    [Fact]
    public void ADoublingChain_WalksWhatItDraws_AndChargesTheSame()
    {
        // Walking level i costs N(i): the group (1), plus two uses (1 each) that each walk level i - 1.
        // N(0) = group + rect = 2, so N(i) = 2 * N(i - 1) + 3: 7, 17, 37. Three levels: defs (1) + the top use (1) + N(3) = 39.
        SvgReadCounts counts = Count(Doubling(3));
        counts.ElementsWalked.ShouldBe(39);
        counts.ElementsCharged.ShouldBe(39);
        counts.CharactersSubstituted.ShouldBe(0);
    }

    [Fact]
    public void ACachedPattern_IsChargedAgainForEachFurtherUse_ButNotWalkedAgain()
    {
        const string body =
            "<defs><pattern id=\"p\" patternUnits=\"userSpaceOnUse\" width=\"4\" height=\"4\"><rect width=\"2\" height=\"2\"/></pattern></defs>" +
            "<rect width=\"10\" height=\"10\" fill=\"url(#p)\"/><rect y=\"20\" width=\"10\" height=\"10\" fill=\"url(#p)\"/><rect y=\"40\" width=\"10\" height=\"10\" fill=\"url(#p)\"/>";
        // Walked: defs (1), three shapes (3), and the tile once: the pattern (1) and its rect (1) = 6.
        // The tile's weight is 2, and the second and third use each charge it again: 6 + 2 * 2 = 10.
        SvgReadCounts counts = Count(body);
        counts.ElementsWalked.ShouldBe(6);
        counts.ElementsCharged.ShouldBe(counts.ElementsWalked + 2 * 2);
    }

    [Fact]
    public void AVarChain_CountsTheCharactersItPutIntoValues()
    {
        // --b takes "red" from --a (3), and the fill takes the value of --b, "red" again (3).
        SvgReadCounts counts = Count("<g style=\"--a: red; --b: var(--a); fill: var(--b)\"><rect width=\"1\" height=\"1\"/></g>");
        counts.CharactersSubstituted.ShouldBe(6);
    }

    [Fact]
    public void ARefusedRead_StillReportsTheWorkItDid()
    {
        var counts = new SvgReadCounts();
        var options = new SvgReadOptions { MaxElements = 1000 };
        var thrown = Should.Throw<InvalidDataException>(() => SvgReader.Parse(SvgTestSupport.Wrap(Doubling(40)), options, counts));
        thrown.Message.ShouldContain("more than 1000 elements");
        // The charge that goes over the limit is counted, and nothing is walked after it.
        counts.ElementsCharged.ShouldBe(1001);
        counts.ElementsWalked.ShouldBe(1001);
    }

    [Fact]
    public void ADocumentWithoutVar_SubstitutesNothing()
    {
        Count("<rect width=\"1\" height=\"1\" fill=\"red\"/>").CharactersSubstituted.ShouldBe(0);
    }
}
