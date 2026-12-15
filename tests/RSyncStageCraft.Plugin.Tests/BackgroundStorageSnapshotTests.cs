namespace RSyncStageCraft.Tests;

public sealed class BackgroundStorageSnapshotTests
{
    [Fact]
    public async Task DrawingDoesNotWaitOrPublishAReadFromThePreviousRoot()
    {
        using var unblock = new ManualResetEventSlim();
        var count = 0;
        var snapshot = new BackgroundStorageSnapshot<string>(TimeSpan.FromHours(1), () =>
        {
            if (Interlocked.Increment(ref count) != 1)
                return "new";
            if (!unblock.Wait(TimeSpan.FromSeconds(5)))
                throw new TimeoutException();
            return "old";
        }, Assert.Fail, "test", default);

        Assert.Equal("loading", snapshot.Get("loading"));
        var first = snapshot.RefreshCompletion;
        snapshot.Reset();
        Assert.Equal("pending", snapshot.Get("pending"));
        Assert.Same(first, snapshot.RefreshCompletion);
        unblock.Set();
        await first;
        Assert.Equal("pending", snapshot.Get("pending"));
        await snapshot.RefreshCompletion;
        Assert.Equal("new", snapshot.Get("pending"));
        Assert.Equal(2, count);
    }

    [Fact]
    public async Task ReadErrorsHideStaleValuesAndLogOnlyTheExceptionTypeOncePerIncident()
    {
        var log = new List<string>();
        var error = false;
        var snapshot = new BackgroundStorageSnapshot<int>(TimeSpan.Zero,
            () => error ? throw new IOException("private location") : 42, log.Add, "stored file status", default);
        Assert.Equal(-1, snapshot.Get(-1));
        await snapshot.RefreshCompletion;
        error = true;
        Assert.Equal(42, snapshot.Get(-1));
        await snapshot.RefreshCompletion;
        Assert.Equal(-1, snapshot.Get(-1));
        await snapshot.RefreshCompletion;
        var line = Assert.Single(log);
        Assert.Contains("IOException", line, StringComparison.Ordinal);
        Assert.DoesNotContain("private location", line, StringComparison.Ordinal);
        error = false;
        snapshot.Get(-1);
        await snapshot.RefreshCompletion;
        error = true;
        Assert.Equal(42, snapshot.Get(-1));
        await snapshot.RefreshCompletion;
        Assert.Equal(2, log.Count);
    }

    [Fact]
    public void UnloadPreventsNewReads()
    {
        var snapshot = new BackgroundStorageSnapshot<int>(TimeSpan.Zero,
            () => throw new InvalidOperationException(), Assert.Fail, "test", new CancellationToken(true));
        var idle = snapshot.RefreshCompletion;
        Assert.Equal(-1, snapshot.Get(-1));
        Assert.Same(idle, snapshot.RefreshCompletion);
    }
}
