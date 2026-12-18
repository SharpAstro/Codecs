namespace SharpAstro.Svg;

/// <summary>
/// The work one read did, counted so a test can bound it without a clock. Filled when the scene is built, also when a
/// limit refuses the read.
/// </summary>
internal sealed class SvgReadCounts
{
    /// <summary>Elements the reader really walked: one for every call of the builder's charge.</summary>
    public long ElementsWalked { get; internal set; }

    /// <summary>What was charged against <see cref="SvgReadOptions.MaxElements"/>: the elements walked, plus a cached pattern's weight at each further use.</summary>
    public long ElementsCharged { get; internal set; }

    /// <summary>The characters <c>var()</c> put into values (what the <see cref="SvgReadOptions.MaxCharacters"/> budget has spent).</summary>
    public long CharactersSubstituted { get; internal set; }
}
