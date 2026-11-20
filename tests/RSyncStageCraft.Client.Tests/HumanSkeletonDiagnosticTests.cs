#if RSC_DEVELOPMENT
using RSyncStageCraft.Core.Actors.Humans;
using RSyncStageCraft.Core.Appearance;

namespace RSyncStageCraft.Tests;

/// <summary>
/// SK-1: the skeleton diagnostic's text names what each side loaded, by the
/// game paths its file serves in Penumbra's map, keeps unmatched and unread
/// facts explicit and never carries a file-system path. Synthetic names only.
/// </summary>
public sealed class HumanSkeletonDiagnosticTests
{
    private const string Hair = "chara/human/c1701/skeleton/hair/h0001/skl_c1701h0001.sklb";
    private const string OtherHair = "chara/human/c0101/skeleton/hair/h0001/skl_c0101h0001.sklb";
    private const string ModFile = @"D:\SyntheticMods\Ears\skl_ears.sklb";
    private const string CacheFile = @"X:\rsc-hv6\cache\0123abcd.blob";

    [Fact]
    public void AVanillaPartialIsNamedByTheGamePathItServes() =>
        Assert.Equal("skeleton hair c1701 0001, vanilla", HumanSkeletonDiagnostic.Loaded(Hair, [new AppearanceResourceEntry(Hair, [Hair])]));

    [Fact]
    public void ARedirectedPartialIsNamedByItsGamePathAndNeverByItsFile()
    {
        var map = new[] { new AppearanceResourceEntry(ModFile, [Hair]) };
        Assert.Equal("skeleton hair c1701 0001, redirected", HumanSkeletonDiagnostic.Loaded(ModFile, map));
        // Penumbra's leading tag and the separator do not matter.
        Assert.Equal("skeleton hair c1701 0001, redirected", HumanSkeletonDiagnostic.Loaded("|tag_1|" + ModFile.Replace('\\', '/'), map));
        // A swap: the actual string is another game path.
        Assert.Equal("skeleton hair c1701 0001, swapped", HumanSkeletonDiagnostic.Loaded(OtherHair, [new AppearanceResourceEntry(OtherHair, [Hair])]));
    }

    [Fact]
    public void OneFileServingSeveralGamePathsNamesEachSorted() =>
        Assert.Equal("skeleton hair c0101 0001, redirected / skeleton hair c1701 0001, redirected",
            HumanSkeletonDiagnostic.Loaded(CacheFile, [new AppearanceResourceEntry(CacheFile, [Hair, OtherHair])]));

    [Theory]
    [InlineData(null, true, "no resource")]
    [InlineData(CacheFile, true, "redirected, not matched")]
    [InlineData(CacheFile, false, "redirected, map not read")]
    [InlineData(Hair, true, "skeleton hair c1701 0001, by name only, not matched")]
    [InlineData(Hair, false, "skeleton hair c1701 0001, by name only, map not read")]
    [InlineData("|tag|", true, "unnamed resource")]
    public void WhatCannotBeEstablishedStaysExplicit(string? file, bool withMap, string expected) =>
        Assert.Equal(expected, HumanSkeletonDiagnostic.Loaded(file, withMap ? new[] { new AppearanceResourceEntry(ModFile, [OtherHair]) } : null));

    [Fact]
    public void TheLineComparesEachPartialAndSaysItNamesNoCause()
    {
        string[] stored = ["skeleton partials: 3", "skeleton 0: bones 10, names a, parents b, reference pose c", "skeleton 1: no resource",
            "skeleton 2: bones 5, names d, parents e, reference pose f"];
        string[] player = ["skeleton partials: 3", stored[1], "skeleton 1: no resource", "skeleton 2: bones 6, names x, parents y, reference pose z"];
        var line = HumanSkeletonDiagnostic.Describe(95, stored,
            [Hair, null, CacheFile], [new AppearanceResourceEntry(Hair, [Hair]), new AppearanceResourceEntry(CacheFile, [Hair])], "read",
            [Hair, null, ModFile], [new AppearanceResourceEntry(Hair, [Hair])], "read", player);

        Assert.Equal("skeleton diagnostic (SK-1; updates since the apply 95; it names what each side loaded, not why they differ): " +
            "partials: actor 3, player now 3, entry 3; " +
            "partial 0: actor skeleton hair c1701 0001, vanilla; player now skeleton hair c1701 0001, vanilla, equal to the entry's yes; " +
            "partial 1: actor no resource; player now no resource, equal to the entry's yes; " +
            "partial 2: actor skeleton hair c1701 0001, redirected; player now redirected, not matched, equal to the entry's no; " +
            "actor map read; player map read.", line);
        Assert.DoesNotContain(@":\", line, StringComparison.Ordinal);
        Assert.DoesNotContain("SyntheticMods", line, StringComparison.Ordinal);
        Assert.DoesNotContain("rsc-hv6", line, StringComparison.Ordinal);
    }

    [Fact]
    public void UnreadSidesAndUnequalCountsAreStated()
    {
        string[] stored = ["skeleton partials: 2", "skeleton 0: bones 10", "skeleton 1: bones 4"];
        var line = HumanSkeletonDiagnostic.Describe(0, stored, [Hair], null, "not used: ownership not held after the Penumbra call (gone)",
            null, null, "not read", null);
        Assert.Contains("partials: actor 1, player now not read, entry 2; ", line, StringComparison.Ordinal);
        Assert.Contains("partial 0: actor skeleton hair c1701 0001, by name only, map not read; player now not read, equal to the entry's not read; ", line, StringComparison.Ordinal);
        Assert.Contains("partial 1: actor no partial; player now not read, equal to the entry's not read; ", line, StringComparison.Ordinal);
        Assert.EndsWith("actor map not used: ownership not held after the Penumbra call (gone); player map not read.", line, StringComparison.Ordinal);
    }
}
#endif
