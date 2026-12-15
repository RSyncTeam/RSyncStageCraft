using System.Text;
using RSyncStageCraft.Core.Storage;

namespace RSyncStageCraft.Ui;

// The short id, for the confirmed delete's step (empty only in tests that do not need it).
internal sealed record AppearanceDebugEntry(string Label, int Files, bool HasProfile, string ShortId = "");
internal sealed record AppearanceDebugLine(DateTimeOffset Time, string Text);
internal sealed record AppearanceDebugSnapshot(
    string SharedStatus, string? SharedStop,
    bool ActionPending, bool SharedBusy, bool SharedAvailable,
    IReadOnlyList<AppearanceDebugEntry> Entries, IReadOnlyList<AppearanceDebugLine> Lines,
    AppearanceDebugLine? FirstStop, string? LastProblem,
    AppearanceSaveOutcome? LastSave = null, AppearanceCatalogueUsage? Usage = null, string? PlayerCaptureBlock = null);

/// <summary>
/// How one Save that the UI started ended. <see cref="Ticket"/> is the
/// number the UI took for that save, so a result can be matched to the save
/// it belongs to; <see cref="ShortId"/> names the new saved look on success.
/// <see cref="Listed"/> is true only when the reload after the save
/// replaced the shown list; a save whose reload failed is still saved.
/// </summary>
internal sealed record AppearanceSaveOutcome(long Ticket, bool Saved, string? ShortId, string Text, bool Listed = false,
    AppearanceBc7Outcome? Bc7 = null)
{
    internal const string ReloadUnavailable = "saved, list reload unavailable";

    /// <summary>The result line for a written entry, with or without the reload.</summary>
    internal static string SavedText(string label, string shortId, bool listed) => listed
        ? $"Saved \"{label}\" ({shortId}) on this PC."
        : $"Saved \"{label}\" ({shortId}) on this PC: {ReloadUnavailable}. Press Load saved looks to list it.";

    /// <summary>The prefix of a capture refusal's full line (the log and "Last save:" keep the full line).</summary>
    internal const string CaptureRefusedPrefix = "RSC HV-5 capture refused: ";

    /// <summary>
    /// The Save popup's short text for a failed save. A capture
    /// refusal loses its diagnostic prefix and starts with a capital letter
    /// ("That label is already used. No entry was written."); any other text is shown as it is.
    /// </summary>
    internal static string PopupText(string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        if (!text.StartsWith(CaptureRefusedPrefix, StringComparison.Ordinal) || text.Length == CaptureRefusedPrefix.Length)
            return text;
        var reason = text[CaptureRefusedPrefix.Length..];
        return char.ToUpperInvariant(reason[0]) + reason[1..];
    }
}

/// <summary>
/// A save's BC7 result for the Saved looks panel, so a
/// Release build shows it without logging it: <see cref="Compact"/> (the
/// converted and kept texture counts) on the "Last save" line, and
/// <see cref="Summary"/> (the kept textures by group, and the other files)
/// on its info marker. No path; the per-texture reasons stay Debug-only.
/// </summary>
internal sealed record AppearanceBc7Outcome(string Compact, string Summary);

internal enum AppearanceSaveStep
{
    /// <summary>No outcome yet for this popup's save, or the outcome belongs to another save: nothing changes.</summary>
    Waiting,
    /// <summary>Saved and listed: close the popup and choose the new look.</summary>
    Revealed,
    /// <summary>Saved, but the shown list does not hold it: keep its identity, stay open and say so.</summary>
    SavedNotListed,
    /// <summary>Refused, cancelled or failed: stay open and show why.</summary>
    NotSaved,
}

/// <summary>
/// The local saved-look store's use and limit, from its last listing.
/// <see cref="Commit"/> is the data root's commit record
/// (root, catalogue id, generation) the listing was made at; Settings, Storage
/// shows the figures only while that record is still the one in use.
/// </summary>
internal sealed record AppearanceCatalogueUsage(long UsedBytes, long LimitBytes, StorageCommitRecord? Commit = null);

/// <summary>
/// The human looks' status for the Appearances tab: the shared run's status
/// and latched stop, the last refusal or failure, and the recent log lines.
/// In-memory UI observations only; no file, provider or game reads. (Its name
/// is kept from the removed debug panel.)
/// </summary>
internal sealed class AppearanceDebugState
{
    internal const int HistoryLimit = 160;
    private readonly object gate = new();
    private readonly Queue<AppearanceDebugLine> lines = new();
    private readonly Func<DateTimeOffset> now;
    private AppearanceDebugLine? firstStop;
    private string? lastProblem;
    private int problemVersion;
    internal int ProblemVersion => Volatile.Read(ref problemVersion);
    private int statusRequested;
    private long saveTickets;
    private AppearanceDebugSnapshot state = new("Shared host unavailable.", null,
        false, false, false, [], [], null, null);

    internal AppearanceDebugState(Func<DateTimeOffset>? now = null) => this.now = now ?? (() => DateTimeOffset.UtcNow);

    // Drawing only requests an observation. The framework thread publishes it;
    // a closed panel does not format or poll runner state every frame.
    internal void RequestStatus() => Interlocked.Exchange(ref statusRequested, 1);
    internal bool TakeStatusRequest() => Interlocked.Exchange(ref statusRequested, 0) != 0;

    internal void Record(string text)
    {
        lock (gate)
        {
            var line = new AppearanceDebugLine(now().ToUniversalTime(), text);
            if (firstStop is null && (text.Contains("STOP at ", StringComparison.Ordinal) ||
                text.Contains("CLEANUP FAILURE", StringComparison.Ordinal)))
                firstStop = line;
            if (text.Contains("STOP at ", StringComparison.Ordinal) || text.Contains("CLEANUP FAILURE", StringComparison.Ordinal) ||
                text.Contains(" refused:", StringComparison.OrdinalIgnoreCase) || text.Contains(" is not drawn:", StringComparison.Ordinal) ||
                text.Contains(" failed (", StringComparison.Ordinal))
            {
                lastProblem = text;
                // Actor command results and rendering failures have their own scene notifications.
                if (!text.Contains(" (Actors) refused:", StringComparison.Ordinal) &&
                    !text.Contains(" is not drawn:", StringComparison.Ordinal))
                    Interlocked.Increment(ref problemVersion);
            }
            lines.Enqueue(line);
            while (lines.Count > HistoryLimit)
                lines.Dequeue();
        }
    }

    internal void Publish(string sharedStatus, string? sharedStop, bool actionPending, bool sharedBusy, bool sharedAvailable,
        string? playerCaptureBlock = null)
    {
        lock (gate)
            state = state with { SharedStatus = sharedStatus, SharedStop = sharedStop, ActionPending = actionPending,
                SharedBusy = sharedBusy, SharedAvailable = sharedAvailable, PlayerCaptureBlock = playerCaptureBlock };
    }

    internal void Catalogue(IEnumerable<AppearanceDebugEntry> entries, AppearanceCatalogueUsage? usage = null)
    {
        lock (gate)
            state = state with { Entries = entries.OrderBy(entry => entry.Label, StringComparer.OrdinalIgnoreCase).ToArray(), Usage = usage ?? state.Usage };
    }

    /// <summary>A new number for one Save the UI starts (never 0, which means no save).</summary>
    internal long NextSaveTicket() => Interlocked.Increment(ref saveTickets);

    /// <summary>
    /// How the save with <paramref name="ticket"/> ended. Only the last
    /// outcome is kept; the UI acts on it only when the ticket is its own.
    /// </summary>
    internal void SaveEnded(long ticket, bool saved, string? shortId, string text, bool listed = false, AppearanceBc7Outcome? bc7 = null)
    {
        if (ticket == 0)
            return;
        lock (gate)
            state = state with { LastSave = new AppearanceSaveOutcome(ticket, saved, saved ? shortId : null, text, saved && listed, bc7) };
    }

    /// <summary>
    /// What the popup whose save has <paramref name="ticket"/> does
    /// with <paramref name="snapshot"/>. It closes and chooses the look only
    /// when the outcome is its own, the entry was saved and listed, and the
    /// shown list holds that identity.
    /// </summary>
    internal static AppearanceSaveStep Step(long ticket, AppearanceDebugSnapshot snapshot)
    {
        if (ticket == 0 || snapshot.LastSave is not { } outcome || outcome.Ticket != ticket)
            return AppearanceSaveStep.Waiting;
        if (!outcome.Saved)
            return AppearanceSaveStep.NotSaved;
        return outcome.Listed && outcome.ShortId is { Length: > 0 } id && snapshot.Entries.Any(entry => entry.ShortId == id)
            ? AppearanceSaveStep.Revealed
            : AppearanceSaveStep.SavedNotListed;
    }

    internal AppearanceDebugSnapshot Snapshot()
    {
        lock (gate)
            return state with { Entries = state.Entries.ToArray(), Lines = lines.ToArray(), FirstStop = firstStop, LastProblem = lastProblem };
    }

    internal static string Report(AppearanceDebugSnapshot snapshot, string connectionState)
    {
        var report = new StringBuilder("RSC human appearance report\n");
        report.AppendLine("Connection: " + connectionState);
        report.AppendLine("Times below are UTC; no access key or profile contents are included.");
        report.AppendLine("Shared: " + snapshot.SharedStatus);
        report.AppendLine("Shared STOP: " + (snapshot.SharedStop ?? "none"));
        report.AppendLine("Last refusal/failure: " + (snapshot.LastProblem ?? "none"));
        if (snapshot.FirstStop is { } first)
            report.AppendLine($"First STOP: {first.Time:O} {first.Text}");
        report.AppendLine($"Recent events (last {HistoryLimit} at most):");
        foreach (var line in snapshot.Lines)
            report.AppendLine($"{line.Time:O} {line.Text}");
        return report.ToString();
    }
}
