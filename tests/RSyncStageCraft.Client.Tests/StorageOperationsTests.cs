using RSyncStageCraft.Core.Storage;

namespace RSyncStageCraft.Tests;

/// <summary>The top-level operation count and the switch's latch.</summary>
public sealed class StorageOperationsTests
{
    [Fact]
    public async Task TheLatchWaitsForOperationsInFlightAndHoldsBackNewOnes()
    {
        var operations = new StorageOperations();
        var first = operations.TryEnter()!;
        var latch = operations.TryLatch()!;
        Assert.True(operations.Latched);

        // The framework thread only checks: it is told to queue.
        Assert.Null(operations.TryEnter());
        var waiting = operations.EnterAsync();
        Assert.False(waiting.IsCompleted);
        var drain = latch.WaitDrainedAsync(TimeSpan.FromSeconds(30));
        Assert.False(drain.IsCompleted);

        first.Dispose();
        Assert.True(await drain);
        Assert.False(waiting.IsCompleted);
        Assert.Equal(0, operations.Active);

        latch.Dispose();
        using var resumed = await waiting;
        Assert.Equal(1, operations.Active);
        Assert.False(operations.Latched);
    }

    [Fact]
    public async Task ADrainThatPassesItsBoundRefusesAndCancelsNothing()
    {
        var operations = new StorageOperations();
        using var slow = operations.TryEnter()!;
        using var latch = operations.TryLatch()!;

        Assert.False(await latch.WaitDrainedAsync(TimeSpan.FromMilliseconds(30)));
        Assert.Equal(1, operations.Active);
    }

    [Fact]
    public void OnlyOneSwitchHoldsTheLatch()
    {
        var operations = new StorageOperations();
        var latch = operations.TryLatch()!;
        Assert.Null(operations.TryLatch());
        latch.Dispose();
        latch.Dispose();
        Assert.NotNull(operations.TryLatch());
    }

    [Fact]
    public async Task ALatchWithNothingInFlightIsDrainedAtOnce()
    {
        var operations = new StorageOperations();
        using var latch = operations.TryLatch()!;
        Assert.True(await latch.WaitDrainedAsync(TimeSpan.Zero));
    }

    [Fact]
    public async Task NoOperationStartsUnseenWhileTheLatchIsSet()
    {
        var operations = new StorageOperations();
        var entered = 0;
        using var stop = new CancellationTokenSource();
        var racers = Enumerable.Range(0, 8).Select(_ => Task.Run(async () =>
        {
            while (!stop.IsCancellationRequested)
            {
                using var operation = await operations.EnterAsync(stop.Token);
                Interlocked.Increment(ref entered);
            }
        })).ToArray();
        for (var round = 0; round < 50; round++)
        {
            using var latch = operations.TryLatch()!;
            Assert.True(await latch.WaitDrainedAsync(TimeSpan.FromSeconds(30)));
            var seen = Volatile.Read(ref entered);
            await Task.Delay(1);
            // While latched and drained nothing is in flight and nothing new starts.
            Assert.Equal(0, operations.Active);
            Assert.Equal(seen, Volatile.Read(ref entered));
        }
        stop.Cancel();
        try
        {
            await Task.WhenAll(racers);
        }
        catch (OperationCanceledException)
        {
            // A racer waiting at the moment of the stop is cancelled; the others end normally.
        }
    }

    [Fact]
    public async Task AWaitingOperationCanBeCancelled()
    {
        var operations = new StorageOperations();
        using var latch = operations.TryLatch()!;
        using var cancel = new CancellationTokenSource();
        var waiting = operations.EnterAsync(cancel.Token);
        cancel.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => waiting);
        Assert.Equal(0, operations.Active);
    }
}
