using RSyncStageCraft.Core.Actors.Humans;

namespace RSyncStageCraft.Tests;

/// <summary>
/// The human pipelines' one scheduled step per update:
/// FIFO within each class with ties by object id, strict release priority
/// while leaving, the K = 3 share otherwise, and the waiting bounds under a
/// sustained mixed load of 20 pipelines. Plain values only.
/// </summary>
public sealed class HumanStepSchedulerTests
{
    private static Guid Id(int value) => new($"00000000-0000-0000-0000-{value:D12}");

    [Fact]
    public void AtMostOneStepIsGrantedPerUpdate()
    {
        var scheduler = new HumanStepScheduler();
        scheduler.BeginUpdate();
        Assert.True(scheduler.Request(Id(1), HumanStepClass.Progress));
        Assert.False(scheduler.Request(Id(2), HumanStepClass.Progress));
        Assert.False(scheduler.Request(Id(3), HumanStepClass.Release));
        // The granted pipeline asking again on the same update is not granted twice.
        Assert.False(scheduler.Request(Id(1), HumanStepClass.Progress));
        scheduler.EndUpdate();
        Assert.Equal(1, scheduler.Grants);
    }

    [Fact]
    public void WithinAClassTheOldestWaiterGoesFirstAndTiesAreBrokenByObjectId()
    {
        var scheduler = new HumanStepScheduler();
        var order = new List<int>();
        var waiting = new HashSet<int> { 3, 1, 2 };
        for (var update = 0; update < 10 && waiting.Count > 0; update++)
        {
            scheduler.BeginUpdate();
            foreach (var id in new[] { 3, 2, 1 })
            {
                if (waiting.Contains(id) && scheduler.Request(Id(id), HumanStepClass.Progress))
                {
                    order.Add(id);
                    waiting.Remove(id);
                }
            }
            scheduler.EndUpdate();
        }
        // Update 1: 3 asks first and is granted (the queue was empty). Then 2 and 1 joined on the same update: 1 before 2.
        Assert.Equal([3, 1, 2], order);
    }

    [Fact]
    public void APipelineThatNeedsAnotherStepJoinsTheBackOfItsQueue()
    {
        var scheduler = new HumanStepScheduler();
        var granted = new List<int>();
        for (var update = 0; update < 6; update++)
        {
            scheduler.BeginUpdate();
            foreach (var id in new[] { 1, 2, 3 })
            {
                if (scheduler.Request(Id(id), HumanStepClass.Progress))
                    granted.Add(id);
            }
            scheduler.EndUpdate();
        }
        // No pipeline takes two steps of one class while another of that class waits.
        Assert.Equal([1, 2, 3, 1, 2, 3], granted);
    }

    [Fact]
    public void WhileLeavingOnlyReleaseStepsAreGrantedAndProgressWaitsWithItsClockFrozen()
    {
        var scheduler = new HumanStepScheduler { Leaving = true };
        for (var update = 0; update < 5; update++)
        {
            scheduler.BeginUpdate();
            Assert.False(scheduler.Request(Id(1), HumanStepClass.Progress));
            scheduler.EndUpdate();
        }
        scheduler.BeginUpdate();
        Assert.False(scheduler.Request(Id(1), HumanStepClass.Progress));
        Assert.True(scheduler.Request(Id(2), HumanStepClass.Release));
        scheduler.EndUpdate();
        // Strict priority: every release goes first, however many progress steps wait.
        var releases = 0;
        for (var update = 0; update < 4; update++)
        {
            scheduler.BeginUpdate();
            Assert.False(scheduler.Request(Id(1), HumanStepClass.Progress));
            for (var id = 10; id < 14; id++)
            {
                if (scheduler.Request(Id(id), HumanStepClass.Release))
                    releases++;
            }
            scheduler.EndUpdate();
        }
        Assert.Equal(4, releases);
    }

    [Fact]
    public void OtherwiseAtMostThreeReleasesInARowThenOneProgressStep()
    {
        var scheduler = new HumanStepScheduler();
        var classes = new List<HumanStepClass>();
        for (var update = 0; update < 12; update++)
        {
            scheduler.BeginUpdate();
            // A progress pipeline and four release pipelines wait on every update.
            if (scheduler.Request(Id(1), HumanStepClass.Progress))
                classes.Add(HumanStepClass.Progress);
            for (var id = 10; id < 14; id++)
            {
                if (scheduler.Request(Id(id), HumanStepClass.Release))
                    classes.Add(HumanStepClass.Release);
            }
            scheduler.EndUpdate();
        }
        Assert.Equal(12, classes.Count);
        // The first update: the progress pipeline asked first with no release queued, so it went first.
        Assert.Equal(HumanStepClass.Progress, classes[0]);
        var run = 0;
        foreach (var stepClass in classes.Skip(1))
        {
            run = stepClass == HumanStepClass.Release ? run + 1 : 0;
            Assert.True(run <= HumanStepScheduler.ReleaseShare);
        }
        Assert.Contains(HumanStepClass.Progress, classes.Skip(1));
    }

    [Fact]
    public void AQueueAloneTakesEveryGrant()
    {
        var scheduler = new HumanStepScheduler();
        var releases = 0;
        for (var update = 0; update < 8; update++)
        {
            scheduler.BeginUpdate();
            if (scheduler.Request(Id(update % 2), HumanStepClass.Release))
                releases++;
            scheduler.EndUpdate();
        }
        Assert.Equal(8, releases);
    }

    [Fact]
    public void APipelineThatStopsAskingLeavesItsQueue()
    {
        var scheduler = new HumanStepScheduler();
        scheduler.BeginUpdate();
        Assert.True(scheduler.Request(Id(1), HumanStepClass.Progress));
        Assert.False(scheduler.Request(Id(2), HumanStepClass.Progress));
        scheduler.EndUpdate();
        Assert.True(scheduler.IsQueued(Id(2), HumanStepClass.Progress));
        // A safety check dropped 2's step: it does not ask, so it no longer waits.
        scheduler.BeginUpdate();
        scheduler.EndUpdate();
        Assert.False(scheduler.IsQueued(Id(2), HumanStepClass.Progress));
        // Asking in the release class leaves the progress queue at once; Forget leaves both.
        scheduler.BeginUpdate();
        Assert.True(scheduler.Request(Id(5), HumanStepClass.Progress));
        Assert.False(scheduler.Request(Id(4), HumanStepClass.Progress));
        Assert.True(scheduler.IsQueued(Id(4), HumanStepClass.Progress));
        Assert.False(scheduler.Request(Id(4), HumanStepClass.Release));
        Assert.False(scheduler.IsQueued(Id(4), HumanStepClass.Progress));
        Assert.True(scheduler.IsQueued(Id(4), HumanStepClass.Release));
        scheduler.Forget(Id(4));
        Assert.False(scheduler.IsQueued(Id(4), HumanStepClass.Release));
        scheduler.EndUpdate();
    }

    [Theory]
    [InlineData(false, 0)]
    [InlineData(true, 0)]
    [InlineData(false, 1)]
    [InlineData(true, 1)]
    [InlineData(false, 2)]
    public void UnderASustainedMixedLoadOfTwentyPipelinesEveryWaitIsWithinItsBound(bool releaseFirstInTickOrder, int pattern)
    {
        // 20 pipelines in object-id order; each keeps asking, alternating between progress and release work, for 400 updates.
        // A wait is counted in updates after the update on which the pipeline first asked; the pipelines ahead of it are
        // its place in its class's queue at the end of that update.
        const int pipelines = 20;
        var scheduler = new HumanStepScheduler();
        var classOf = new HumanStepClass[pipelines];
        var since = new long[pipelines];
        var ahead = new int[pipelines];
        var worst = new Dictionary<HumanStepClass, long> { [HumanStepClass.Progress] = 0, [HumanStepClass.Release] = 0 };
        var exceeded = new List<string>();
        for (var index = 0; index < pipelines; index++)
        {
            classOf[index] = pattern switch
            {
                0 => index % 2 == 0 ? HumanStepClass.Progress : HumanStepClass.Release,
                1 => index < 10 ? HumanStepClass.Progress : HumanStepClass.Release,
                _ => index < 19 ? HumanStepClass.Release : HumanStepClass.Progress,
            };
            since[index] = -1;
        }
        for (var update = 1; update <= 400; update++)
        {
            scheduler.BeginUpdate();
            var joined = new List<int>();
            var order = Enumerable.Range(0, pipelines).OrderBy(index => releaseFirstInTickOrder && classOf[index] == HumanStepClass.Release ? 0 : 1)
                .ThenBy(index => index).ToArray();
            foreach (var index in order)
            {
                if (since[index] < 0)
                {
                    since[index] = update;
                    ahead[index] = 0;
                    joined.Add(index);
                }
                if (!scheduler.Request(Id(index), classOf[index]))
                    continue;
                var waited = update - since[index];
                var p = ahead[index];
                var bound = classOf[index] == HumanStepClass.Progress
                    ? (p + 1) * (HumanStepScheduler.ReleaseShare + 1)
                    : p + 2 + p / HumanStepScheduler.ReleaseShare;
                if (waited > bound)
                    exceeded.Add($"{classOf[index]} {index}: {waited} > {bound}");
                worst[classOf[index]] = Math.Max(worst[classOf[index]], waited);
                // The next step of this pipeline is of the other class.
                classOf[index] = classOf[index] == HumanStepClass.Progress ? HumanStepClass.Release : HumanStepClass.Progress;
                since[index] = -1;
            }
            scheduler.EndUpdate();
            foreach (var index in joined.Where(index => since[index] >= 0))
                ahead[index] = scheduler.Position(Id(index), classOf[index]);
        }
        Assert.Empty(exceeded);
        // With at most 19 ahead: progress within 80 updates, release within 27.
        Assert.True(worst[HumanStepClass.Progress] <= 80, worst[HumanStepClass.Progress].ToString());
        Assert.True(worst[HumanStepClass.Release] <= 27, worst[HumanStepClass.Release].ToString());
    }
}
