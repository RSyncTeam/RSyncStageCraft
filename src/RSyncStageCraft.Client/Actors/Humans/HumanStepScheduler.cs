namespace RSyncStageCraft.Core.Actors.Humans;

/// <summary>The two classes of a human pipeline's scheduled steps.</summary>
public enum HumanStepClass
{
    /// <summary>Removal, a stop's undo, and the release order after a scene exit.</summary>
    Release,

    /// <summary>Spawn, draw, apply, assignment and redraw.</summary>
    Progress,
}

/// <summary>
/// One pipeline's view of the shared token. A baseline asks it
/// immediately before one scheduled step (one invocation of an existing phase
/// method that makes native or provider calls) and runs that step only when
/// it is granted. Without a gate, the baseline runs every step
/// immediately.
/// </summary>
public interface IHumanActorStepGate
{
    /// <summary>Game thread: true when this pipeline may take its next step of <paramref name="stepClass"/> on this update.</summary>
    bool Request(HumanStepClass stepClass);
}

/// <summary>
/// At most one scheduled step per framework update
/// across the human pipelines. Game thread only.
/// <list type="bullet">
/// <item><b>Two classes,</b> each a FIFO queue ordered by the update on which
/// the pipeline first asked for its next step, ties broken by object id. A
/// pipeline that needs another step joins the back of its class's queue again,
/// so none takes two steps of one class while another of that class
/// waits.</item>
/// <item><b>While the host is leaving</b> (a scene exit, a disconnect or
/// actor-host loss, a stop or the unload): strict release priority, and no
/// progress step is granted.</item>
/// <item><b>Otherwise</b>, while both queues hold a pipeline, at most
/// <see cref="ReleaseShare"/> consecutive release grants, then one progress
/// grant. A queue alone takes every grant.</item>
/// <item><b>Only waiting pipelines are queued.</b> A pipeline that did not ask
/// on an update (its step was dropped by a safety check, or it no longer needs
/// one) leaves its queue at <see cref="EndUpdate"/>.</item>
/// </list>
/// The bounds that follow, counted in updates after the update
/// on which a pipeline first asked, with <c>p</c> (or <c>r</c>) the pipelines
/// ahead of it in its class's queue at the end of that update: a progress
/// step is granted within <c>(p + 1) × (K + 1)</c> updates, a release step
/// within <c>r + 2 + floor(r / K)</c>. With at most 19 ahead, 80 and 27. They
/// bound the wait for the token only, not the game's own waits. The creature
/// host keeps its own pacing and never asks.
/// </summary>
public sealed class HumanStepScheduler
{
    /// <summary>K: consecutive release grants while a progress step waits.</summary>
    public const int ReleaseShare = 3;

    private readonly List<Entry> release = [];
    private readonly List<Entry> progress = [];
    private readonly HashSet<Guid> askedThisUpdate = [];
    private long update;
    private bool granted;
    private int consecutiveReleases;

    private sealed record Entry(Guid Pipeline, long Since);

    /// <summary>True while the host is leaving: release grants only (set by the host before its pipelines run).</summary>
    public bool Leaving { get; set; }

    /// <summary>The update counter (one per <see cref="BeginUpdate"/>).</summary>
    public long Update => update;

    /// <summary>Grants made so far (tests and the host's status).</summary>
    public long Grants { get; private set; }

    public int Waiting(HumanStepClass stepClass) => (stepClass == HumanStepClass.Release ? release : progress).Count;

    /// <summary>How many pipelines are ahead of <paramref name="pipeline"/> in <paramref name="stepClass"/>'s queue; −1 when it is not in it.</summary>
    public int Position(Guid pipeline, HumanStepClass stepClass) =>
        (stepClass == HumanStepClass.Release ? release : progress).FindIndex(entry => entry.Pipeline == pipeline);

    /// <summary>True when <paramref name="pipeline"/> is waiting in <paramref name="stepClass"/>'s queue.</summary>
    public bool IsQueued(Guid pipeline, HumanStepClass stepClass) =>
        (stepClass == HumanStepClass.Release ? release : progress).Any(entry => entry.Pipeline == pipeline);

    /// <summary>Called once at the start of each framework update, before any pipeline runs.</summary>
    public void BeginUpdate()
    {
        update++;
        granted = false;
        askedThisUpdate.Clear();
    }

    /// <summary>
    /// Called once at the end of each framework update: a pipeline that did
    /// not ask on this update leaves its queue (it no longer waits).
    /// </summary>
    public void EndUpdate()
    {
        release.RemoveAll(entry => !askedThisUpdate.Contains(entry.Pipeline));
        progress.RemoveAll(entry => !askedThisUpdate.Contains(entry.Pipeline));
    }

    /// <summary>Removes a pipeline from both queues (it ended, or it moved to the release class).</summary>
    public void Forget(Guid pipeline)
    {
        release.RemoveAll(entry => entry.Pipeline == pipeline);
        progress.RemoveAll(entry => entry.Pipeline == pipeline);
    }

    /// <summary>
    /// Game thread: <paramref name="pipeline"/> asks for one step of
    /// <paramref name="stepClass"/> on this update. It joins the class's queue
    /// if it is not in it, and is granted only when it is at the head of the
    /// class that is due and no step was granted yet on this update. A progress
    /// request while <see cref="Leaving"/> is never granted. A pipeline asking
    /// in one class leaves the other class's queue.
    /// </summary>
    public bool Request(Guid pipeline, HumanStepClass stepClass)
    {
        askedThisUpdate.Add(pipeline);
        var queue = stepClass == HumanStepClass.Release ? release : progress;
        var other = stepClass == HumanStepClass.Release ? progress : release;
        other.RemoveAll(entry => entry.Pipeline == pipeline);
        if (!queue.Any(entry => entry.Pipeline == pipeline))
        {
            queue.Add(new Entry(pipeline, update));
            // FIFO by the update on which each first asked, ties broken by object id.
            queue.Sort(static (left, right) => left.Since != right.Since ? left.Since.CompareTo(right.Since) : left.Pipeline.CompareTo(right.Pipeline));
        }
        if (granted || Due() is not { } due || due != stepClass || queue[0].Pipeline != pipeline)
            return false;
        queue.RemoveAt(0);
        granted = true;
        Grants++;
        if (stepClass == HumanStepClass.Release)
            consecutiveReleases = progress.Count > 0 ? consecutiveReleases + 1 : 0;
        else
            consecutiveReleases = 0;
        return true;
    }

    /// <summary>The class due for this update's grant, or null when nothing may be granted.</summary>
    private HumanStepClass? Due()
    {
        if (Leaving)
            return release.Count > 0 ? HumanStepClass.Release : null;
        if (release.Count > 0 && progress.Count > 0)
            return consecutiveReleases < ReleaseShare ? HumanStepClass.Release : HumanStepClass.Progress;
        if (release.Count > 0)
            return HumanStepClass.Release;
        return progress.Count > 0 ? HumanStepClass.Progress : null;
    }

    /// <summary>One pipeline's gate on this scheduler.</summary>
    public IHumanActorStepGate GateFor(Guid pipeline) => new Gate(this, pipeline);

    private sealed class Gate(HumanStepScheduler scheduler, Guid pipeline) : IHumanActorStepGate
    {
        public bool Request(HumanStepClass stepClass) => scheduler.Request(pipeline, stepClass);
    }
}
