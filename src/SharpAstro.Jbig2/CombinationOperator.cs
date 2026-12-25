namespace SharpAstro.Jbig2;

/// <summary>
/// How a region bitmap is merged into the page it is placed on — the external
/// combination operator of T.88 §7.4.1.5 (also the page default combination
/// operator of §7.4.8.5).
/// </summary>
internal enum CombinationOperator
{
    /// <summary>Set a page pixel black if either it or the region pixel is black.</summary>
    Or = 0,

    /// <summary>Keep a page pixel black only where the region pixel is black too.</summary>
    And = 1,

    /// <summary>Black where exactly one of the two is black.</summary>
    Xor = 2,

    /// <summary>Black where the two agree.</summary>
    Xnor = 3,

    /// <summary>Overwrite the page pixels with the region's, ignoring what was there.</summary>
    Replace = 4,
}
