using RSyncStageCraft.Ui;

namespace RSyncStageCraft.Tests;

/// <summary>
/// UI 1: the Actors here count line. It counts the scene's desired actors
/// only, humans and creatures against the one shared actor limit, with the
/// one-human limit shown beside it.
/// </summary>
public sealed class ActorsHereCountsTests
{
#if RSC_DEVELOPMENT
    [Theory]
    [InlineData(0, 0, "0 of at most 8 actors · Human 0 of 1 · Non-Human 0")]
    [InlineData(1, 0, "1 of at most 8 actors · Human 1 of 1 · Non-Human 0")]
    [InlineData(0, 3, "3 of at most 8 actors · Human 0 of 1 · Non-Human 3")]
    [InlineData(1, 7, "8 of at most 8 actors · Human 1 of 1 · Non-Human 7")]
    public void TheLineShowsTheCombinedCountAndEachKind(int humans, int nonHumans, string expected) =>
        Assert.Equal(expected, ActorsHereCounts.Text(humans, nonHumans));
#else
    [Theory]
    [InlineData(0, "0 of at most 8 actors · Non-Human 0")]
    [InlineData(8, "8 of at most 8 actors · Non-Human 8")]
    public void TheLineShowsTheCountOfNonHumans(int nonHumans, string expected) =>
        Assert.Equal(expected, ActorsHereCounts.Text(nonHumans));
#endif
}
