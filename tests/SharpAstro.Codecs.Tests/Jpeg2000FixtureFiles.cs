namespace SharpAstro.Codecs.Tests;

/// <summary>
/// The JPEG 2000 fixtures a test walks when it takes every file of a folder: each codestream, JP2 and JPX file of the
/// folders named, in ordinal order, less <see cref="LargeScan"/>. One list, so a fixture left out of the walks is left
/// out of all of them.
/// </summary>
internal static class Jpeg2000FixtureFiles
{
    /// <summary>
    /// The Internet Archive scan at full size: 35 KB that decodes to 2455 x 4076 x 3 samples, about 2,400 times a
    /// 64 x 64 fixture. Walked by every fixture theory it was 14 of their 948 rows and most of their cost: measured on
    /// a 4-core machine, the JPEG 2000 tests ran 31 s with a 2.0 GB test host with it, and 6 s and 0.6 GB without. A
    /// mutation run pays that once per bug. <see cref="Jpeg2000InternetArchiveScanTests"/> decodes it on its own,
    /// against OpenJPEG; the walks keep the same scan's page (819 x 1359) and the 512 x 512 crop, which have its
    /// structure (RLCP, ICT, 5 levels, 9/7, a QCC, 64 x 64 code-blocks, one tile) and every decode path it has: both
    /// JPEG 2000 mutation lists catch every bug without it.
    /// </summary>
    internal const string LargeScan = "ia-addresssettingfo01miss-p1-large.jp2";

    /// <summary>The files, as the folder under <c>Fixtures/</c> and the file's name.</summary>
    internal static IEnumerable<(string Folder, string Name)> In(params string[] folders)
    {
        foreach (var folder in folders)
        {
            foreach (var path in Directory.EnumerateFiles(Path.Combine(AppContext.BaseDirectory, "Fixtures", folder)).Order(StringComparer.Ordinal))
            {
                var name = Path.GetFileName(path);
                if (Path.GetExtension(name) is ".j2k" or ".jp2" or ".jpx" && name != LargeScan) yield return (folder, name);
            }
        }
    }

    /// <summary>The files, as a path relative to <c>Fixtures/</c>: the form the theories take.</summary>
    internal static IEnumerable<string> Paths(params string[] folders) =>
        In(folders).Select(file => Path.Combine(file.Folder, file.Name));
}
