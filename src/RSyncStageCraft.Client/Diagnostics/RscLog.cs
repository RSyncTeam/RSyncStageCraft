namespace RSyncStageCraft.Core.Diagnostics;

/// <summary>
/// Grouped revision C2 (quiet Release logging, the owner's rule): normal
/// status belongs in the UI; the game log keeps actual problems. A log
/// delegate (<see cref="Action{T}"/> of string) is still passed everywhere
/// as before, and calling it logs a problem. A call site that reports
/// routine status calls <see cref="Routine"/> instead (or
/// <see cref="Report"/> when the same line is routine or a problem by its
/// outcome), so each line is classified where it is written, never by its
/// text. A delegate bound to an <see cref="IRscLogTarget"/> (the plugin's
/// <see cref="RscLogSink"/>, or <see cref="Wrap"/>) receives routine lines
/// separately; any other delegate (a test's recorder) receives both kinds
/// unchanged.
/// </summary>
public static class RscLog
{
    /// <summary>A routine status line: hidden at the game log's default level in a Release build.</summary>
    public static void Routine(this Action<string>? log, string text)
    {
        if (log is null)
            return;
        if (log.Target is IRscLogTarget target)
            target.Routine(text);
        else
            log(text);
    }

    /// <summary>A line that is a problem only when <paramref name="problem"/> is true (a failed cleanup, a residue), routine otherwise.</summary>
    public static void Report(this Action<string>? log, bool problem, string text)
    {
        if (problem)
            log?.Invoke(text);
        else
            log.Routine(text);
    }

    /// <summary>
    /// A log that also hands every line to <paramref name="observe"/> (for
    /// example a diagnostic record) and keeps the routine and problem kinds
    /// apart on the way to <paramref name="inner"/>.
    /// </summary>
    public static Action<string> Wrap(Action<string> inner, Action<string> observe)
    {
        ArgumentNullException.ThrowIfNull(inner);
        ArgumentNullException.ThrowIfNull(observe);
        return new Wrapped(inner, observe).Problem;
    }

    private sealed class Wrapped(Action<string> inner, Action<string> observe) : IRscLogTarget
    {
        public void Problem(string text)
        {
            observe(text);
            inner(text);
        }

        public void Routine(string text)
        {
            observe(text);
            inner.Routine(text);
        }
    }
}

/// <summary>A log delegate's target that keeps routine lines apart (see <see cref="RscLog"/>).</summary>
public interface IRscLogTarget
{
    void Routine(string text);
}

/// <summary>
/// The plugin's log sink. A development build logs both kinds at
/// Information, as before. A Release build logs a problem as a warning and a
/// routine line at Debug, which the game log hides at its default level.
/// Pass <see cref="Problem"/> as the log delegate.
/// </summary>
public sealed class RscLogSink : IRscLogTarget
{
    private readonly Action<string> information;
    private readonly Action<string> warning;
    private readonly Action<string> debug;
    private readonly bool development;

    public RscLogSink(Action<string> information, Action<string> warning, Action<string> debug, bool development)
    {
        this.information = information ?? throw new ArgumentNullException(nameof(information));
        this.warning = warning ?? throw new ArgumentNullException(nameof(warning));
        this.debug = debug ?? throw new ArgumentNullException(nameof(debug));
        this.development = development;
    }

    public void Problem(string text) => (development ? information : warning)(text);

    public void Routine(string text) => (development ? information : debug)(text);
}
