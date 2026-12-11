using RSyncStageCraft.Ui;

namespace RSyncStageCraft.Tests;

/// <summary>
/// UI 1: the Actors here count line. It counts the scene's desired actors
/// only, humans and creatures against the one shared actor limit (C20: 20,
/// in any mix, with no separate human cap).
/// </summary>
public sealed class ActorsHereCountsTests
{
    [Theory]
    [InlineData(0, 0, "0 of at most 20 actors · Human 0 · Non-Human 0")]
    [InlineData(1, 0, "1 of at most 20 actors · Human 1 · Non-Human 0")]
    [InlineData(0, 3, "3 of at most 20 actors · Human 0 · Non-Human 3")]
    [InlineData(1, 19, "20 of at most 20 actors · Human 1 · Non-Human 19")]
    [InlineData(20, 0, "20 of at most 20 actors · Human 20 · Non-Human 0")]
    [InlineData(10, 10, "20 of at most 20 actors · Human 10 · Non-Human 10")]
    public void TheLineShowsTheCombinedCountAndEachKind(int humans, int nonHumans, string expected) =>
        Assert.Equal(expected, ActorsHereCounts.Text(humans, nonHumans));
}
