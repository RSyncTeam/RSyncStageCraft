using RSyncStageCraft.Core.Diagnostics;

namespace RSyncStageCraft.Tests;

/// <summary>
/// Release logging: a check
/// that runs every update logs an error when it first happens, never once per
/// frame, and at most its cap per load.
/// </summary>
public sealed class RepeatedLogLimitTests
{
    [Fact]
    public void ARepeatIsNotLoggedAndAClearLetsItBeLoggedAgain()
    {
        var limit = new RepeatedLogLimit();
        Assert.Equal("error (IOException).", limit.Line("error (IOException)."));
        for (var frame = 0; frame < 1_000; frame++)
            Assert.Null(limit.Line("error (IOException)."));

        // Another error is logged; the check then succeeds, and the first error coming back is logged again.
        Assert.NotNull(limit.Line("error (UnauthorizedAccessException)."));
        limit.Clear();
        Assert.NotNull(limit.Line("error (IOException)."));
    }

    [Fact]
    public void AlternatingErrorsStopAtTheCapAndTheLastLineSaysSo()
    {
        var limit = new RepeatedLogLimit(cap: 3);
        var lines = new List<string>();
        for (var frame = 0; frame < 1_000; frame++)
        {
            if (limit.Line(frame % 2 == 0 ? "a." : "b.") is { } line)
                lines.Add(line);
            if (frame % 3 == 0)
                limit.Clear();
        }

        Assert.Equal(3, lines.Count);
        Assert.Contains("not logged until the plugin is reloaded", lines[^1], StringComparison.Ordinal);
        Assert.Throws<ArgumentOutOfRangeException>(() => new RepeatedLogLimit(cap: 0));
    }
}
