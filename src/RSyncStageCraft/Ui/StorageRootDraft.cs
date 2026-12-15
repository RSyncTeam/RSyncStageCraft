using RSyncStageCraft.Core.Appearance;
using RSyncStageCraft.Core.Storage;

namespace RSyncStageCraft.Ui;

internal enum StorageDraftState
{
    /// <summary>The draft names the data root in use (or is empty on the older default): nothing to apply.</summary>
    Unchanged,
    /// <summary>The draft cannot be a data root; <see cref="StorageDraftCheck.Refusal"/> says why.</summary>
    Invalid,
    /// <summary>The draft may be applied: the full check, the scan and the switch then run.</summary>
    Ready,
}

/// <summary>A draft's per-frame check: its state, its normalized root when ready, and why not when invalid.</summary>
internal readonly record struct StorageDraftCheck(StorageDraftState State, string? Root, string? Refusal);

/// <summary>
/// Refresh an untouched draft when the active root changes. Never overwrite an edit on opening Settings.
/// Per-frame <see cref="Check"/> validates syntax and overlap only. Defer filesystem checks to
/// <c>StorageLocationRun.CheckRoot</c> on submission.
/// </summary>
internal sealed class StorageRootDraft
{
    /// <summary>The default data root that "Restore default" targets.</summary>
    internal const string DefaultRoot = StorageLayout.NewInstallationRoot;

    internal const string OverlapsSettings =
        "That folder overlaps the plugin's settings folder, where configuration and credentials stay; choose another folder.";
    internal const string OverlapsActive = "That folder is inside, or contains, the data root in use; choose a separate folder.";

    private bool filled;
    private string? filledFrom;

    /// <summary>The field's text (ImGui edits it in place).</summary>
    internal string Text = string.Empty;

    /// <summary>The data root the draft was last filled from (null: the older default, or never filled).</summary>
    internal string? FilledFrom => filledFrom;

    /// <summary>
    /// Each frame the field is drawn: fills the draft from <paramref name="activeRoot"/>
    /// the first time, and again when the data root in use has changed and
    /// the draft still shows the earlier one.
    /// </summary>
    internal void Observe(string? activeRoot)
    {
        if (filled && SameText(filledFrom, activeRoot))
            return;
        var untouched = !filled || Text == (filledFrom ?? string.Empty);
        filled = true;
        filledFrom = activeRoot;
        if (untouched)
            Text = activeRoot ?? string.Empty;
    }

    /// <summary>Back to the data root in use.</summary>
    internal void Revert() => Text = filledFrom ?? string.Empty;

    /// <summary>The per-frame check (string work only; no file system call).</summary>
    internal static StorageDraftCheck Check(string? text, string? activeRoot, string configDirectory)
    {
        if (string.IsNullOrWhiteSpace(text) && activeRoot is null)
            return new(StorageDraftState.Unchanged, null, null);
        if (StorageDestination.Normalize(text, out var refusal) is not { } full)
            return new(StorageDraftState.Invalid, null, refusal);
        var active = activeRoot is null ? null : StorageDestination.Normalize(activeRoot, out _);
        if (active is not null && string.Equals(full, active, StringComparison.OrdinalIgnoreCase))
            return new(StorageDraftState.Unchanged, active, null);
        if (StorageDestination.Normalize(configDirectory, out _) is { } settings && StorageDestination.Overlaps(full, settings))
            return new(StorageDraftState.Invalid, null, OverlapsSettings);
        if (active is not null && StorageDestination.Overlaps(full, active))
            return new(StorageDraftState.Invalid, null, OverlapsActive);
        return new(StorageDraftState.Ready, full, null);
    }

    /// <summary>"Restore default" is offered while a data root can be chosen and the one in use is not the default.</summary>
    internal static bool OffersDefault(bool canChoose, string? activeRoot) =>
        canChoose && !(activeRoot is not null && StorageDestination.Normalize(activeRoot, out _) is { } active &&
            string.Equals(active, StorageDestination.Normalize(DefaultRoot, out _), StringComparison.OrdinalIgnoreCase));

    /// <summary>The age after which a scan is not used for a switch without scanning again.</summary>
    internal static readonly TimeSpan ScanAge = TimeSpan.FromMinutes(2);

    /// <summary>
    /// Skip confirmation only for a complete managed-root scan younger than <see cref="ScanAge"/>. Require a
    /// readable catalogue ID, an in-budget cache and readable saved files. Retention records, links or
    /// foreign files require review.
    /// <para>An existing healthy catalogue alone needs no prompt. Confirm hands-off roots with their notice.
    /// Trim an over-limit managed cache immediately after switching.</para>
    /// </summary>
    internal static bool SwitchesWithoutAsking(StorageScanResult scan, DateTime utcNow) =>
        scan.Complete && scan.Retention == StorageScanRetention.None && !scan.CatalogueIdUnreadable &&
        scan.LinkEntries == 0 && scan.ForeignFiles == 0 && scan.WillBeMode == StorageRootMode.Managed &&
        !scan.OverLimit && scan.LooksWithMissingFiles == 0 && scan.UnreadableLooks == 0 &&
        utcNow - scan.FinishedUtc <= ScanAge;

    internal const string TrimWarning =
        "Its downloads are over their limit: after the change RSC manages this folder and removes unused downloads above the limit " +
        "(saved looks are not touched).";
    internal const string IncompleteTrimWarning =
        "The scan did not finish, so its download figures are lower bounds: after the change RSC manages this folder and removes unused " +
        "downloads above the limit if there are any (saved looks are not touched).";

    /// <summary>
    /// The trim warning a confirmation shows for a root RSC would manage: over
    /// its limit, or not known to be within it
    /// because the scan did not finish. Null for a hands-off root.
    /// </summary>
    internal static string? TrimNote(StorageScanResult scan) =>
        scan.WillBeMode != StorageRootMode.Managed ? null
        : scan.OverLimit ? TrimWarning
        : !scan.Complete ? IncompleteTrimWarning
        : null;

    /// <summary>
    /// The line after a switch. Nothing is moved or copied and the old data
    /// root is left as it is; a managed root's own clean-up (downloads above
    /// the limit, damaged downloads, RSC's leftover temporary files) may
    /// remove files in the new root, so no "nothing deleted" is claimed.
    /// </summary>
    internal static string Switched(string root, bool handsOff) =>
        "Saved looks and downloads now use " + root + ". Nothing was moved or copied, and the old data root was left as it is. " +
        (handsOff
            ? "It holds files RSC did not write, so RSC deletes nothing there on its own (hands-off)."
            : "RSC manages this folder: it keeps the downloads within their limit and removes damaged downloads and its own leftover temporary files.");

    /// <summary>
    /// Whether the section missed a frame since it was last drawn (another
    /// tab, the header collapsed, the window closed): a pending scan result
    /// is then dropped, so opening Settings later never starts a switch.
    /// </summary>
    internal static bool MissedFrames(int lastDrawnFrame, int frame) => lastDrawnFrame != 0 && frame - lastDrawnFrame > 1;

    private static bool SameText(string? left, string? right) => string.Equals(left, right, StringComparison.Ordinal);
}

/// <summary>The compact use lines, bound to the data root they were measured at.</summary>
internal static class StorageUsageText
{
    internal const string NotListed = "not listed yet";
    internal const string NotListedNote =
        "Shown after the saved looks of this data root are listed (Appearances lists them when it is shown, and after Scan/Refresh or a data root change).";

    /// <summary>
    /// The saved looks' use: shown only when it was listed at the data root,
    /// catalogue and generation in use now; otherwise "not listed yet" (after a
    /// switch the earlier root's figures are never shown).
    /// </summary>
    internal static string SavedLooks(AppearanceCatalogueUsage? usage, StorageCommitRecord? current) =>
        usage is { Commit: { } listedAt } && current is not null && listedAt == current
            ? $"{AppearanceCaptureText.Size(usage.UsedBytes)} of {AppearanceCaptureText.Size(usage.LimitBytes)}"
            : NotListed;

    /// <summary>The download cache's use (the current session's own cache, so always the data root in use).</summary>
    internal static string DownloadCache(long totalBytes, long limitBytes, int entries) =>
        $"{AppearanceCaptureText.Size(totalBytes)} of {AppearanceCaptureText.Size(limitBytes)} · {entries} file(s)";
}

/// <summary>
/// Bind confirmation to the displayed root, catalogue ID, generation and draft. Arming it makes no changes.
/// Discard it permanently if any input changes, a storage step starts, the default becomes unavailable or the
/// section skips a frame.
/// </summary>
internal sealed class StorageDefaultConfirmation
{
    internal readonly record struct Binding(string? ActiveRoot, string? CatalogueId, long? Generation, string DraftText);

    private Binding? armed;

    internal bool Armed => armed is not null;

    /// <summary>The first click: armed against what is shown now (nothing else changes).</summary>
    internal void Arm(Binding now) => armed = now;

    /// <summary>Cancel, or any other step that makes the question stale.</summary>
    internal void Cancel() => armed = null;

    /// <summary>Each frame, before it is drawn: dropped unless still bound to exactly what is shown, offered and idle.</summary>
    internal void Observe(Binding now, bool offered, bool idle)
    {
        if (armed is { } bound && (bound != now || !offered || !idle))
            armed = null;
    }

    /// <summary>Confirm: true (and disarmed) only when the confirmation is still armed and bound; then the checked switch runs.</summary>
    internal bool TryConfirm(Binding now, bool offered, bool idle)
    {
        Observe(now, offered, idle);
        if (armed is null)
            return false;
        armed = null;
        return true;
    }
}
