using RSyncStageCraft.Core.Storage;

namespace RSyncStageCraft.Core.Actors.Humans;

/// <summary>
/// The one writer of one hold root's retention records,
/// owned by the shared human host. Every human pipeline has its own hold set
/// (<see cref="Open"/>), which can close only its own handles and never writes
/// the journal or the marker. Thread safe: one lock covers the coordinator and
/// every set it opened.
/// <list type="bullet">
/// <item><b>The union.</b> The journal lists the union, by hash, of every
/// pipeline's retained holds, and at <see cref="DetachAll"/> every active hold
/// too.</item>
/// <item><b>Every write lists the whole union,</b> under the one lock. The
/// marker is set first, with the total number of retained handles (the
/// existing <c>Math.Max</c> rule), then the journal.</item>
/// <item><b>The journal never shrinks within a process.</b> A hash, once
/// listed, stays listed: a confirmed release by another pipeline closes that
/// pipeline's handles and rewrites nothing.</item>
/// <item><b>Shared files.</b> Two pipelines that hold the same stored file
/// each own their own handle. When one releases (confirmed) and the other
/// retains, only the first one's handle closes, and the hash stays listed;
/// when both retain, it is listed once and both handles stay open.</item>
/// <item><b>Failure</b> of a journal or marker write is reported ("NOT
/// WRITTEN", "NOT SET"); the handles stay open regardless.</item>
/// </list>
/// Retained holds block every pipeline's new <see cref="HumanCatalogueHoldSet.Take"/>
/// for the rest of the load.
/// <para>A pipeline that leaves the host retires its set
/// (<see cref="Retire"/>). A retired set refuses every later take. One with no
/// hold left is unregistered at once, so bookkeeping is bounded by the live
/// pipelines plus the sets that still hold something, not by the admissions
/// of the load. A set that still holds a retained (or active) hold stays
/// registered until <see cref="DetachAll"/>; the journal's hashes are never
/// removed.</para>
/// </summary>
public sealed class HumanRetentionCoordinator
{
    private readonly List<HumanCatalogueHoldSet> sets = [];
    private readonly SortedSet<string> listed = new(StringComparer.Ordinal);
    private readonly string prefix;
    private bool detached;

    public HumanRetentionCoordinator(string root, HumanCatalogueProcess process, Action<string> log, string prefix)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(root);
        Root = root;
        Process = process;
        Log = log ?? throw new ArgumentNullException(nameof(log));
        this.prefix = prefix ?? throw new ArgumentNullException(nameof(prefix));
    }

    internal object Gate { get; } = new();

    internal string Root { get; }

    internal HumanCatalogueProcess Process { get; }

    internal Action<string> Log { get; }

    /// <summary>Test seam: detaches one handle so that disposal no longer closes it (production: <see cref="HumanCatalogueHoldSet.DetachHandle"/>).</summary>
    internal Func<FileStream, bool> Detacher { get; set; } = HumanCatalogueHoldSet.DetachHandle;

    /// <summary>Test seam: the same-process marker (production: <see cref="HumanCatalogueRetentionMarker.TrySet"/>).</summary>
    internal Func<HumanCatalogueProcess, int, bool> MarkerWriter { get; set; } = HumanCatalogueRetentionMarker.TrySet;

    /// <summary>Test seam: the journal write (production: <see cref="HumanCatalogueJournal.TryWrite"/>).</summary>
    internal Func<string, HumanCatalogueProcess, IEnumerable<string>, bool> JournalWriter { get; set; } = HumanCatalogueJournal.TryWrite;

    /// <summary>Test seam: called with each journal write's list and each marker count, in order ("marker n", "journal h1,h2").</summary>
    internal Action<string>? Trace { get; set; }

    /// <summary>One pipeline's own hold set, logging under <paramref name="pipelinePrefix"/>.</summary>
    public HumanCatalogueHoldSet Open(string pipelinePrefix)
    {
        lock (Gate)
        {
            var set = new HumanCatalogueHoldSet(this, pipelinePrefix);
            sets.Add(set);
            return set;
        }
    }

    /// <summary>
    /// <paramref name="set"/>'s pipeline has left the host. The set
    /// refuses every later take; with no hold left it is unregistered,
    /// otherwise it stays registered with its holds (retained holds stay open
    /// and listed until <see cref="DetachAll"/>). Idempotent.
    /// </summary>
    public void Retire(HumanCatalogueHoldSet set)
    {
        ArgumentNullException.ThrowIfNull(set);
        lock (Gate)
        {
            set.RetiredUnsafe = true;
            if (set.ActiveUnsafe.Count == 0 && set.RetainedUnsafe.Count == 0)
                sets.Remove(set);
        }
    }

    /// <summary>
    /// Tags <paramref name="set"/> with
    /// the storage session whose files it takes next (the session its
    /// preparation captured). Called before the take, so the set is never
    /// counted under another session while it holds files.
    /// </summary>
    public void Tag(HumanCatalogueHoldSet set, object? session)
    {
        ArgumentNullException.ThrowIfNull(set);
        lock (Gate)
            set.TagUnsafe = session;
    }

    /// <summary>Live data root: true while any set tagged with <paramref name="session"/> holds a file (active or retained).</summary>
    public bool Holding(object session)
    {
        ArgumentNullException.ThrowIfNull(session);
        lock (Gate)
            return sets.Any(set => ReferenceEquals(set.TagUnsafe, session) && set.ActiveUnsafe.Count + set.RetainedUnsafe.Count > 0);
    }

    /// <summary>Live data root: true while any set tagged with <paramref name="session"/> keeps retained holds (until the game exits).</summary>
    public bool Retaining(object session)
    {
        ArgumentNullException.ThrowIfNull(session);
        lock (Gate)
            return sets.Any(set => ReferenceEquals(set.TagUnsafe, session) && set.RetainedUnsafe.Count > 0);
    }

    /// <summary>The sets registered now (live pipelines and sets that still hold something).</summary>
    public int Registered
    {
        get
        {
            lock (Gate)
                return sets.Count;
        }
    }

    /// <summary>
    /// Under the lock: a retired set whose last hold was just closed by
    /// a confirmed release is unregistered.
    /// </summary>
    internal void Released(HumanCatalogueHoldSet set)
    {
        if (set.RetiredUnsafe && set.ActiveUnsafe.Count == 0 && set.RetainedUnsafe.Count == 0)
            sets.Remove(set);
    }

    /// <summary>Every pipeline's active holds.</summary>
    public int Active
    {
        get
        {
            lock (Gate)
                return sets.Sum(set => set.ActiveUnsafe.Count);
        }
    }

    /// <summary>Every pipeline's retained holds (handles).</summary>
    public int Retained
    {
        get
        {
            lock (Gate)
                return RetainedUnsafe();
        }
    }

    /// <summary>The hashes the journal lists in this process (never fewer over time).</summary>
    public IReadOnlyList<string> Listed
    {
        get
        {
            lock (Gate)
                return listed.ToArray();
        }
    }

    /// <summary>True after <see cref="DetachAll"/>: no set takes a hold again.</summary>
    public bool Detached
    {
        get
        {
            lock (Gate)
                return detached;
        }
    }

    internal int RetainedUnsafe() => sets.Sum(set => set.RetainedUnsafe.Count);

    internal bool DetachedUnsafe => detached;

    /// <summary>
    /// One pipeline's confirmation is missing: the marker with the new total,
    /// then the journal with the whole union, then that pipeline's active holds
    /// stay open in its retained set. Nothing is retried.
    /// </summary>
    internal void Retain(HumanCatalogueHoldSet set, string why)
    {
        ArgumentNullException.ThrowIfNull(set);
        ArgumentNullException.ThrowIfNull(why);
        lock (Gate)
        {
            if (set.ActiveUnsafe.Count == 0)
                return;
            var moving = set.ActiveUnsafe.Count;
            var marked = Mark(RetainedUnsafe() + moving);
            foreach (var hold in set.ActiveUnsafe)
                listed.Add(hold.Hash);
            var written = Write();
            set.RetainedUnsafe.AddRange(set.ActiveUnsafe);
            set.ActiveUnsafe.Clear();
            Log(prefix + $"holds retained: {moving} file(s) of this human stay open and protected ({why}); {RetainedUnsafe()} retained in all, " +
                $"{listed.Count} hash(es) listed; retention journal {(written ? "written" : "NOT WRITTEN")}; same-process marker " +
                $"{(marked ? "set" : "NOT SET")}; no new shared human until unload; the other humans continue; nothing is retried.");
        }
    }

    /// <summary>
    /// The unload that did not finish: every pipeline's active holds move
    /// to retained in one write (the marker first, then the union).
    /// </summary>
    public void RetainAll(string why)
    {
        ArgumentNullException.ThrowIfNull(why);
        lock (Gate)
        {
            var moving = sets.Sum(set => set.ActiveUnsafe.Count);
            if (moving == 0)
                return;
            var marked = Mark(RetainedUnsafe() + moving);
            foreach (var set in sets)
            {
                foreach (var hold in set.ActiveUnsafe)
                    listed.Add(hold.Hash);
            }
            var written = Write();
            foreach (var set in sets)
            {
                set.RetainedUnsafe.AddRange(set.ActiveUnsafe);
                set.ActiveUnsafe.Clear();
            }
            Log(prefix + $"holds retained: {moving} file(s) stay open and protected ({why}); {RetainedUnsafe()} retained in all; retention journal " +
                $"{(written ? "written" : "NOT WRITTEN")}; same-process marker {(marked ? "set" : "NOT SET")}; nothing is retried.");
        }
    }

    /// <summary>
    /// Unload, once, for every pipeline: the marker with the total, the journal
    /// with the union of every retained and active hold, then every handle
    /// detached and left open until the game exits. A detach that fails is
    /// reported per hash ("hold lost, file unprotected") and that handle closed.
    /// </summary>
    public void DetachAll()
    {
        lock (Gate)
        {
            if (detached)
                return;
            detached = true;
            var all = sets.SelectMany(set => set.RetainedUnsafe.Concat(set.ActiveUnsafe)).ToList();
            if (all.Count == 0)
                return;
            var marked = Mark(all.Count);
            foreach (var hold in all)
                listed.Add(hold.Hash);
            var written = Write();
            var holding = sets.Count(set => set.RetainedUnsafe.Count + set.ActiveUnsafe.Count > 0);
            var kept = 0;
            var lost = new List<string>();
            foreach (var hold in all)
            {
                bool done;
                try
                {
                    done = Detacher(hold.Stream);
                }
                catch (Exception exception) when (exception is not OutOfMemoryException)
                {
                    done = false;
                }
                if (done)
                {
                    kept++;
                    continue;
                }
                lost.Add(hold.ShortHash);
                HumanCatalogueHoldSet.Close(hold);
            }
            foreach (var set in sets)
            {
                set.RetainedUnsafe.Clear();
                set.ActiveUnsafe.Clear();
            }
            // The load's shared storage in-use lock stays with the retained files (only when one was kept).
            if (kept > 0)
                StorageInUseRetention.DetachWithRetained(Detacher, Log, prefix);
            Log(prefix + $"unload: {kept} held file(s) of {holding} human pipeline(s) detached and left open until the game exits; " +
                $"{listed.Count} hash(es) listed; retention journal {(written ? "written" : "NOT WRITTEN")}; same-process marker " +
                $"{(marked ? "set" : "NOT SET")}; " +
                (written || marked ? "the next load in this game process refuses HV-5 spawn and capture."
                    : "NEITHER RECORD WAS KEPT: a reload in this game process would not refuse; restart the game before any HV-5 step."));
            foreach (var hash in lost)
                Log(prefix + $"hold lost, file unprotected ({hash}).");
        }
    }

    private bool Mark(int count)
    {
        Trace?.Invoke($"marker {count}");
        try
        {
            return MarkerWriter(Process, count);
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            return false;
        }
    }

    private bool Write()
    {
        var hashes = listed.ToList();
        Trace?.Invoke("journal " + string.Join(",", hashes));
        try
        {
            return JournalWriter(Root, Process, hashes);
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            return false;
        }
    }
}
