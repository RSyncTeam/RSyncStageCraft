using RSyncStageCraft.Core.Diagnostics;

namespace RSyncStageCraft.Tests;

/// <summary>
/// Release routes problems to Warning and routine messages to Debug. Development logs both at Information.
/// Recording delegates receive the original messages.
/// </summary>
public sealed class RscLogTests
{
    private sealed class Levels
    {
        internal List<string> Information { get; } = [];
        internal List<string> Warning { get; } = [];
        internal List<string> Debug { get; } = [];

        internal RscLogSink Sink(bool development) => new(Information.Add, Warning.Add, Debug.Add, development);
    }

    [Fact]
    public void AReleaseSinkLogsProblemsAsWarningsAndRoutineLinesAtDebug()
    {
        var levels = new Levels();
        Action<string> log = levels.Sink(development: false).Problem;
        log.Routine("routine");
        log("problem");
        log.Report(false, "routine outcome");
        log.Report(true, "failed outcome");
        Assert.Empty(levels.Information);
        Assert.Equal(new[] { "problem", "failed outcome" }, levels.Warning);
        Assert.Equal(new[] { "routine", "routine outcome" }, levels.Debug);
    }

    [Fact]
    public void ADevelopmentSinkLogsBothKindsAtInformationAsBefore()
    {
        var levels = new Levels();
        Action<string> log = levels.Sink(development: true).Problem;
        log.Routine("routine");
        log("problem");
        Assert.Equal(new[] { "routine", "problem" }, levels.Information);
        Assert.Empty(levels.Warning);
        Assert.Empty(levels.Debug);
    }

    [Fact]
    public void APlainDelegateGetsEveryLineAndANullLogIsSilent()
    {
        var lines = new List<string>();
        Action<string> log = lines.Add;
        log.Routine("routine");
        log.Report(true, "problem");
        Assert.Equal(new[] { "routine", "problem" }, lines);
        Action<string>? none = null;
        none.Routine("ignored");
        none.Report(true, "ignored");
    }

    [Fact]
    public void AWrappedLogObservesEveryLineAndKeepsTheKindsApart()
    {
        var levels = new Levels();
        var observed = new List<string>();
        var log = RscLog.Wrap(levels.Sink(development: false).Problem, observed.Add);
        log.Routine("routine");
        log("problem");
        Assert.Equal(new[] { "routine", "problem" }, observed);
        Assert.Equal(new[] { "routine" }, levels.Debug);
        Assert.Equal(new[] { "problem" }, levels.Warning);
        Assert.Empty(levels.Information);
    }
}
