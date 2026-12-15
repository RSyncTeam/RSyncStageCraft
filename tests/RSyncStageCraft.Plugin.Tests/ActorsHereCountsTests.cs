using RSyncStageCraft.Ui;

namespace RSyncStageCraft.Tests;

/// <summary>
/// The Actors here count line. It counts the scene's desired actors
/// only, humans and creatures against the one shared actor limit (20,
/// in any mix, with no separate human cap).
/// </summary>
public sealed class ActorsHereCountsTests
{
    [Theory]
    [InlineData(0, 0, "0 / 20 · Human 0 · Creature 0")]
    [InlineData(1, 0, "1 / 20 · Human 1 · Creature 0")]
    [InlineData(0, 3, "3 / 20 · Human 0 · Creature 3")]
    [InlineData(1, 19, "20 / 20 · Human 1 · Creature 19")]
    [InlineData(20, 0, "20 / 20 · Human 20 · Creature 0")]
    [InlineData(10, 10, "20 / 20 · Human 10 · Creature 10")]
    public void TheLineShowsTheCombinedCountAndEachKind(int humans, int nonHumans, string expected) =>
        Assert.Equal(expected, ActorsHereCounts.Text(humans, nonHumans));
}
