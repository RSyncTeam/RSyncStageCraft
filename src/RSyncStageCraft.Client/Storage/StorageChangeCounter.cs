namespace RSyncStageCraft.Core.Storage;

/// <summary>
/// One storage session's count of committed file
/// changes (a saved look's blob or entry, or a downloaded file). The
/// stored-file worker reads it before a round lists the files and again when
/// the round ends, so a change made while a round ran is never marked
/// covered. Each session has its own counter: a write to another session's
/// store or cache never bumps this one. Thread safe.
/// </summary>
public sealed class StorageChangeCounter
{
    private long value;

    public long Value => Interlocked.Read(ref value);

    /// <summary>A file was committed (published under its final name).</summary>
    public void Bump() => Interlocked.Increment(ref value);
}
