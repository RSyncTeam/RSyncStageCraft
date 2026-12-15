using System.Diagnostics;
using RSyncStageCraft.Core.Diagnostics;

namespace RSyncStageCraft;

internal sealed class StorageSnapshot<T>(TimeSpan interval)
{
    private readonly object sync = new();
    private long? updated;
    private T value = default!;

    internal T Get(Func<T> read)
    {
        lock (sync)
        {
            if (updated is not { } time || Stopwatch.GetElapsedTime(time) >= interval)
            {
                value = read();
                updated = Stopwatch.GetTimestamp();
            }
            return value;
        }
    }

    internal void Reset()
    {
        lock (sync)
            updated = null;
    }
}

/// <summary>Display data only. Mutating operations recheck the underlying records.</summary>
internal sealed class BackgroundStorageSnapshot<T>(
    TimeSpan interval, Func<T> read, Action<string> log, string subject, CancellationToken stopping)
{
    private readonly object sync = new();
    private readonly RepeatedLogLimit problems = new();
    private long revision;
    private long? updated;
    private T value = default!;
    private bool failed;
    private Task refresh = Task.CompletedTask;

    internal Task RefreshCompletion
    {
        get
        {
            lock (sync)
                return refresh;
        }
    }

    // A reset can race a read during a root switch or a preference change. Keep
    // the old reader single-flight, but discard its result even if it succeeds.
    internal void Reset()
    {
        lock (sync)
        {
            revision++;
            updated = null;
            value = default!;
        }
    }

    internal T? Latest
    {
        get
        {
            lock (sync)
                return updated.HasValue && !failed ? value : default;
        }
    }

    internal T Get(T initial)
    {
        lock (sync)
        {
            if (refresh.IsCompleted && !stopping.IsCancellationRequested &&
                (updated is not { } time || Stopwatch.GetElapsedTime(time) >= interval))
                refresh = Start(revision);
            return updated.HasValue && !failed ? value : initial;
        }
    }

    private Task Start(long started) => Task.Run(() => Refresh(started));

    private void Refresh(long started)
    {
        if (stopping.IsCancellationRequested)
            return;
        T result;
        string? failure = null;
        try
        {
            result = read();
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            result = default!;
            failure = $"RSC storage: could not refresh {subject} ({exception.GetType().Name}).";
        }

        lock (sync)
        {
            if (started != revision || stopping.IsCancellationRequested)
                return;
            updated = Stopwatch.GetTimestamp();
            failed = failure is not null;
            value = result;
        }
        if (failure is null)
            problems.Clear();
        else if (problems.Line(failure) is { } line)
            log(line);
    }
}
