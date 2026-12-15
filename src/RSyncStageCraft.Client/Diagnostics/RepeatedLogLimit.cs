namespace RSyncStageCraft.Core.Diagnostics;

/// <summary>
/// Release logging: a check
/// that runs every update logs an error when it first happens, never once per
/// frame. A repeat of the last message logged is not logged again; another
/// message is, up to <see cref="Cap"/> lines per load in all, after which the
/// check is silent until the next load. <see cref="Clear"/> (the check
/// succeeded) lets the same message be logged again if it comes back, still
/// within the cap. Thread safe.
/// </summary>
public sealed class RepeatedLogLimit
{
    private readonly object sync = new();
    private string? last;
    private int logged;

    public RepeatedLogLimit(int cap = DefaultCap)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(cap, 1);
        Cap = cap;
    }

    public const int DefaultCap = 10;

    /// <summary>The most lines logged per load.</summary>
    public int Cap { get; }

    /// <summary>
    /// The line to log for <paramref name="message"/>, or null when it is not
    /// logged. The last allowed line says that further errors are not logged.
    /// </summary>
    public string? Line(string message)
    {
        ArgumentNullException.ThrowIfNull(message);
        lock (sync)
        {
            if (logged >= Cap || string.Equals(last, message, StringComparison.Ordinal))
                return null;
            last = message;
            logged++;
            return logged == Cap ? message + " Further errors of this check are not logged until the plugin is reloaded." : message;
        }
    }

    /// <summary>The check succeeded: the next error is logged even if it repeats the last one (within the cap).</summary>
    public void Clear()
    {
        lock (sync)
            last = null;
    }
}
