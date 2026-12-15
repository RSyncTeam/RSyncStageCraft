using RSyncStageCraft.Core.Actors.Humans;

namespace RSyncStageCraft.Tests;

/// <summary>A process-presence answer and a comparing delete, for the retention rule's tests.</summary>
internal sealed class JournalCleanupFakes : IProcessPresence, IGuardedFileDelete
{
    private readonly Func<int, ProcessPresence> presence;

    internal JournalCleanupFakes(Func<int, ProcessPresence> presence) => this.presence = presence;

    internal List<int> Queried { get; } = [];

    internal int Deletes { get; private set; }

    /// <summary>Runs between the probe and the delete (a writer replacing the journal, for example).</summary>
    internal Action<string>? BeforeDelete { get; set; }

    internal HumanCatalogueJournalCleanup Cleanup => new(this, this);

    internal static HumanCatalogueJournalCleanup Answering(ProcessPresence answer) => new JournalCleanupFakes(_ => answer).Cleanup;

    public ProcessPresence Query(int processId)
    {
        Queried.Add(processId);
        return presence(processId);
    }

    public bool DeleteIfUnchanged(string file, byte[] expected)
    {
        BeforeDelete?.Invoke(file);
        if (!File.Exists(file) || !File.ReadAllBytes(file).AsSpan().SequenceEqual(expected))
            return false;
        File.Delete(file);
        Deletes++;
        return true;
    }
}
