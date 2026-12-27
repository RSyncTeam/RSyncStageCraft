using System.Diagnostics;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface;
using Dalamud.Interface.Utility.Raii;
using RSyncStageCraft.Core.Appearance;
using RSyncStageCraft.Core.Storage;

namespace RSyncStageCraft.Ui;

/// <summary>
/// Route storage changes through <see cref="StorageLocationRun"/> or the connection. The picker only edits a
/// draft. Validate the requested root on submission, then scan it off the draw thread.
/// <para>A clean scan can switch immediately. Require confirmation for incomplete scans, retention records or
/// unreadable catalogue IDs. A manual copy can only be adopted as a separate copy. Confirm destructive
/// maintenance before it runs.</para>
/// <para>Keep previous location records even when hidden. Credentials and configuration stay in the plugin
/// settings folder. Show refusals and recovery actions inline.</para>
/// </summary>
internal sealed class StorageSection
{
    private static readonly System.Numerics.Vector4 Waiting = new(0.95f, 0.8f, 0.35f, 1f);

    internal const string SavedLooksLabel = "Saved looks: ";
    internal const string DownloadCacheLabel = "Download cache: ";
    internal const string ServerNote =
        "For server storage, connect and choose View server usage above.";
    internal const string CacheNote =
        "RSC can free unused downloads when the cache fills. Files needed by visible actors stay available.";

    internal const string RootLabel = "Root directory##storage-root";
    internal const string OlderDefault = "Settings folder (older default)";
    internal const string ChooseHint = "Choose a folder, for example " + StorageLayout.NewInstallationRoot;
    internal const string RootNote =
        "The folder that holds your saved looks and downloads. \"Use folder\" checks the folder, scans it (read only), then changes the " +
        "data root at once, with no reload: nothing is moved or copied, and the old data root stays as it is (its download cache " +
        "stays on disk until you clear it). Actors already shown stay drawn from the old data root until they are removed. " +
        "Configuration and credentials always stay in the plugin's settings folder. After a data root change or a copy, do not go back " +
        "to an older RSyncStageCraft build: it does not know about the new data root.";
    internal const string PickerTip = "Choose Storage Directory: browse to a folder. It only fills Root directory; press Use folder to apply it.";
    internal const string DefaultTip = "Use " + StorageLayout.NewInstallationRoot + ", checked and scanned first like any other folder. You confirm first.";
    internal const string DefaultQuestion =
        "Switch the data root to " + StorageLayout.NewInstallationRoot + "? It is checked and scanned first. Nothing is moved or copied.";
    internal const string ManagedNote =
        "RSC keeps the downloads here within their limit and removes its own leftover and damaged files on its own.";
    internal const string HandsOffNote =
        "This folder holds files RSC did not write, so RSC never deletes anything here on its own: only the actions under Advanced, " +
        "each after a confirmation, remove files.";
    internal const string SeparateCopyNote =
        "Those saved looks are a copy of a data root RSC already knows. \"Use as a separate copy\" gives the copy its own new " +
        "catalogue id, so the two are kept apart from then on; nothing else in the folder is changed.";

    internal const string CopyNote =
        "\"Copy my saved looks here\" copies your saved looks into the empty or new folder in Root directory when the plugin next loads, " +
        "verifies them, then switches over; the old folder is kept, marked as moved, and never used again. Appearances are unavailable " +
        "during that load. Downloads are not copied.";
    internal const string TakeOverNote =
        "Take over only if no other installation on this PC uses that folder with an older RSyncStageCraft build: an older build takes no " +
        "root lock, so a take-over could succeed while it is still using the folder. An installation that is running this build holds the " +
        "folder, and the take-over is then refused.";

    internal const string CompressionTitle = "Compression (NTFS, optional)";
    internal const string CompressionNote =
        "Compression saves disk space only: the limits above still count each file's full size. \"Compress RSC files\" applies at once, " +
        "with no reload: new files are compressed from then on, and existing files in RSC's own folders are compressed in the background, " +
        "one at a time, while appearances are not in use. Turning it off stops compressing new files; nothing is decompressed " +
        "automatically. Each changed file is checked against its hash; a mismatch stops the work and keeps the file as found. " +
        "It is on by default when nothing was saved before; a choice saved by an earlier build is kept.";
    internal const string DecompressScope =
        "Decompresses every saved-look and download file in the folders RSC compressed at this data root. It cannot tell a file RSC " +
        "compressed from one you compressed yourself in the same folders, so it decompresses both. Files in folders you compressed " +
        "yourself, or that RSC could not tell were its own, are left as they are.";
    internal const string UpgradeNotice =
        "This build compresses existing files in the background while \"Compress RSC files\" is on. Your setting was already on in an " +
        "earlier build, so nothing existing is compressed until you confirm.";

    private readonly StorageFolderPicker picker;
    private readonly StorageRootDraft draft = new();
    private readonly StorageDefaultConfirmation restoreDefault = new();
    private string? message;
    private string? locationMessage;
    private string? compressionMessage;
    private string? confirming;
    private Task<RSyncStageCraft.Core.Actors.Humans.RemovalPreview?>? removalPreview;
    private bool noOlderBuild;
    // The picker open this section started (0: none).
    private int pickerOpen;
    // Live data root: the scan or change running off the framework thread, its result line, the scanned root, a hand copy.
    private Task? busy;
    private CancellationTokenSource? busyCancel;
    private string? finished;
    private ScannedRoot? scanned;
    // The scan whose result may still be shown; a drop increases it, so a dropped scan's late result is ignored.
    private int scanSerial;
    private bool scanning;
    private int lastDrawnFrame;
    private string? handCopyRoot;

    internal StorageSection(StorageFolderPicker picker)
    {
        this.picker = picker ?? throw new ArgumentNullException(nameof(picker));
    }

    internal void Draw(PluginConnection connection)
    {
        using var id = ImRaii.PushId("storage");
        ImGui.PushTextWrapPos(0f);
        var storage = connection.Storage;
        // A scan result never outlives the section's being shown, so opening Settings later
        // never starts a switch (a scan still running is cancelled; a switch already running is left to finish).
        var frame = ImGui.GetFrameCount();
        if (StorageRootDraft.MissedFrames(lastDrawnFrame, frame))
        {
            DropPendingScan();
            restoreDefault.Cancel();
        }
        lastDrawnFrame = frame;
        TakeFinished();
        TakePicked();

        DrawUsage(connection);
        ImGui.Spacing();
        DrawCompression(connection);
        ImGui.Separator();
        ImGui.TextUnformatted("Storage location");
        DrawLocation(connection);
        ImGui.Spacing();
        if (ImGui.TreeNode("Advanced##storage-advanced"))
        {
            try
            {
                DrawAdvanced(storage);
            }
            finally
            {
                ImGui.TreePop();
            }
        }
        ImGui.PopTextWrapPos();
    }

    /// <summary>The picker this section opened: kept open while the section is drawn, and its chosen folder taken into the draft.</summary>
    private void TakePicked()
    {
        if (pickerOpen == 0)
            return;
        if (picker.TryTake(pickerOpen, out var folder))
        {
            restoreDefault.Cancel();
            draft.Text = folder;
            pickerOpen = 0;
            return;
        }
        if (picker.IsOpen && picker.Generation == pickerOpen)
            picker.KeepOpen();
        else
        {
            // Cancelled, closed or failed: the draft stays as it was.
            pickerOpen = 0;
            if (picker.Error is { } failed)
                locationMessage = failed;
        }
    }

    /// <summary>The two compact use lines, each with its note as a tooltip.</summary>
    private static void DrawUsage(PluginConnection connection)
    {
        AppearanceCatalogueUsage? savedUsage = null;
        string savedLooks;
        string savedLooksNote;
        if (connection.HumanAppearanceDebug is not { } run)
        {
            savedLooks = "unavailable on this client";
            savedLooksNote = ServerNote;
        }
        else if (run.CatalogueRoot is null)
        {
            savedLooks = "unavailable: no data root is in use";
            savedLooksNote = ServerNote;
        }
        else
        {
            savedUsage = run.Debug.Snapshot().Usage;
            savedLooks = StorageUsageText.SavedLooks(savedUsage, connection.Storage.Commit);
            savedLooksNote = (savedLooks == StorageUsageText.NotListed ? StorageUsageText.NotListedNote + " " : string.Empty) + ServerNote;
        }
        ImGui.TextUnformatted(SavedLooksLabel + savedLooks);
        HumanLookControls.Info("Saved looks stay on this PC until you remove them. " + savedLooksNote);
        if (savedUsage is { } listed && savedLooks != StorageUsageText.NotListed)
            PanelWidgets.Usage(string.Empty, listed.UsedBytes, listed.LimitBytes);

        if (connection.AppearanceCache is { } cache)
        {
            var usage = cache.Usage;
            ImGui.TextUnformatted(DownloadCacheLabel + StorageUsageText.DownloadCache(usage.TotalBytes, usage.LimitBytes, usage.Entries));
            HumanLookControls.Info(CacheNote + $" Unused files may be evicted. Now {usage.InUseEntries} file(s) in use.");
            PanelWidgets.Usage(string.Empty, usage.TotalBytes, usage.LimitBytes);
        }
        else
        {
            ImGui.TextUnformatted(DownloadCacheLabel + "unavailable");
            HumanLookControls.Info("The download cache's folder could not be prepared for this data root.");
        }
    }

    /// <summary>
    /// The root directory field and its actions, what
    /// this load did, the available roots and the live data root change.
    /// The draft is validated, scanned read-only,
    /// and changed to at once (confirmed only for a special scan result).
    /// </summary>
    private void DrawLocation(PluginConnection connection)
    {
        var storage = connection.Storage;
        var startup = storage.Startup;
        var activeRoot = storage.Ready ? storage.ActiveRoot : null;
        var canChoose = storage.Ready || storage.CanRecoverRoot;
        draft.Observe(activeRoot);

        bool entered;
        using (ImRaii.Disabled(!canChoose))
        {
            ImGui.SetNextItemWidth(Math.Max(ImGui.GetContentRegionAvail().X * 0.6f, ImGui.GetFontSize() * 12f));
            entered = ImGui.InputTextWithHint(RootLabel, storage.Ready && activeRoot is null ? OlderDefault : ChooseHint, ref draft.Text,
                StorageDestination.MaximumRootLength, ImGuiInputTextFlags.EnterReturnsTrue);
            ImGui.SameLine();
            bool pick;
            using (ImRaii.PushFont(UiBuilder.IconFont))
                pick = ImGui.Button(FontAwesomeIcon.Folder.ToIconString() + "##storage-pick");
            HumanLookControls.ItemTooltip(PickerTip);
            if (pick)
                OpenPicker();
        }
        HumanLookControls.Info(RootNote);

        // The per-frame check: string work only (no file system call); the full check runs on the click.
        var check = StorageRootDraft.Check(draft.Text, activeRoot, storage.Layout.ConfigDirectory);
        if (check.State == StorageDraftState.Invalid && canChoose && check.Refusal is { } invalid)
            ImGui.TextColored(Waiting, invalid);
        var idle = !Busy && !storage.Switching;
        using (ImRaii.Disabled(!canChoose || !idle || check.State != StorageDraftState.Ready))
        {
            if (ImGui.Button("Use folder##storage-use") || entered && check.State == StorageDraftState.Ready && canChoose && idle)
                Apply(storage, check);
        }
        ImGui.SameLine();
        var openable = storage.Sessions.Current?.Root ?? connection.HumanAppearanceDebug?.CatalogueRoot;
        using (ImRaii.Disabled(openable is null))
            OpenFolder("Open folder##storage-open", openable ?? string.Empty);
        if (storage.Sessions.Current is not null)
        {
            ImGui.SameLine();
            using (ImRaii.Disabled(!idle))
            {
                if (ImGui.Button("Scan/Refresh##storage-refresh"))
                    Background(storage, "Scanning the data root (read only)...",
                        async token => DescribeRefresh(await storage.ScanAndRefreshAsync(token).ConfigureAwait(false)));
            }
            HumanLookControls.ItemTooltip("Recounts the downloads and scans the data root, read only; nothing is deleted.");
        }
        // The first click only asks; Confirm runs the same checked path as Use folder. The question is bound to what is
        // shown now and dropped when that changes (see StorageDefaultConfirmation).
        var offered = StorageRootDraft.OffersDefault(canChoose, activeRoot);
        var bound = new StorageDefaultConfirmation.Binding(activeRoot, storage.Commit?.CatalogueId, storage.Commit?.Generation, draft.Text);
        restoreDefault.Observe(bound, offered, idle);
        if (offered && !restoreDefault.Armed)
        {
            ImGui.SameLine();
            using (ImRaii.Disabled(!idle))
            {
                if (ImGui.Button("Restore default##storage-default"))
                    restoreDefault.Arm(bound);
            }
            HumanLookControls.ItemTooltip(DefaultTip);
        }
        if (restoreDefault.Armed)
        {
            ImGui.TextColored(Waiting, DefaultQuestion);
            if (ImGui.Button("Confirm##storage-default-confirm") && restoreDefault.TryConfirm(bound, offered, idle))
            {
                draft.Text = StorageRootDraft.DefaultRoot;
                Apply(storage, StorageRootDraft.Check(draft.Text, activeRoot, storage.Layout.ConfigDirectory));
            }
            ImGui.SameLine();
            if (ImGui.Button("Cancel##storage-default-cancel"))
                restoreDefault.Cancel();
        }
        if (message is { } opened)
            ImGui.TextColored(Waiting, opened);

        // The status line: the step running (with Cancel) or its result.
        if (storage.MoveText is { } moving)
            ImGui.TextColored(Waiting, moving);
        if (storage.Switching && storage.SwitchText is { } switchingText)
            ImGui.TextColored(Waiting, switchingText);
        if (locationMessage is { } said)
            ImGui.TextColored(Waiting, said);
        if (Busy && busyCancel is { IsCancellationRequested: false } running)
        {
            ImGui.SameLine();
            if (ImGui.Button("Cancel##storage-busy"))
                running.Cancel();
        }

        if (!storage.Ready && startup.Kind == StorageStartupKind.Unavailable)
            ImGui.TextColored(Waiting, "The data root is unavailable for this load.");
        foreach (var note in startup.Notes)
            ImGui.TextColored(Waiting, note);
        if (startup.Folders.Count != 0)
        {
            ImGui.TextDisabled("Folders involved (nothing in them was changed or deleted unless a line above says so):");
            foreach (var folder in startup.Folders)
                ImGui.TextDisabled("  " + folder);
        }
        DrawRootIssue(storage, startup.RootIssue);
        DrawSetupFolders(storage);
        DrawLeftoverRedirect(storage);

        if (storage.FirstLoadChoice is { } firstRoot)
        {
            ImGui.TextUnformatted("At the next reload: set up " + firstRoot + " as this installation's data root (every check runs again then).");
            if (ImGui.Button("Reload now##storage-first-reload"))
                locationMessage = connection.OpenReload()
                    ? "Dalamud's plugin list is open at this plugin: turn it off and on there to reload (or restart the game)."
                    : "The plugin list could not be opened; reload the plugin from Dalamud's plugin list, or restart the game.";
            ImGui.SameLine();
            if (ImGui.Button("Withdraw##storage-first-root"))
                locationMessage = storage.WithdrawFirstLoadChoice() ?? "Withdrawn: the next reload uses the default data root again.";
        }
        var (hasPending, pendingRoot) = storage.Pending;
        if (hasPending)
        {
            ImGui.TextUnformatted("At the next load: " + (pendingRoot is null ? "copy saved looks back to the settings folder." : "copy saved looks to " + pendingRoot + "."));
            if (ImGui.Button("Cancel the pending copy"))
                locationMessage = storage.Withdraw() ? "The pending copy was cancelled." : "The pending copy could not be cancelled.";
        }

        if (handCopyRoot is { } copy)
        {
            ImGui.TextDisabled(SeparateCopyNote);
            if (ImGui.Button("Use as a separate copy##storage-separate-copy"))
                CheckAndScan(storage, copy, separateCopy: true, again: false);
            ImGui.SameLine();
            if (ImGui.Button("Cancel##storage-separate-copy"))
                handCopyRoot = null;
        }
        DrawScanned(storage);

        if (storage.Sessions.Current is { } session)
        {
            if (session.Cache.Mode == AppearanceCacheMode.HandsOff)
            {
                ImGui.TextUnformatted("Mode: hands-off");
                HumanLookControls.Info(HandsOffNote);
            }
            if (session.Refusals.StaleRetention)
                ImGui.TextColored(Waiting, "A stale retention record holds spawning and capture here; clear it under Advanced.");
        }
    }

    /// <summary>Opens the picker at the draft (only recorded here: its folders are read at its own draw, outside every ImGui scope).</summary>
    private void OpenPicker()
    {
        restoreDefault.Cancel();
        pickerOpen = picker.Open(draft.Text);
        // Only a failure replaces the status line; a refusal or result shown now stays.
        if (pickerOpen == 0)
            locationMessage = picker.Error;
    }

    /// <summary>Use folder, Enter or Restore default: a ready draft goes through the full check, the scan and the switch.</summary>
    private void Apply(StorageLocationRun storage, StorageDraftCheck check)
    {
        restoreDefault.Cancel();
        if (check.State == StorageDraftState.Invalid)
        {
            locationMessage = check.Refusal;
            return;
        }
        if (check is not { State: StorageDraftState.Ready, Root: { } root })
            return;
        CheckAndScan(storage, root, separateCopy: false, again: false);
    }

    /// <summary>
    /// Steps 2 and 3: the checks on the framework thread
    /// (Penumbra's mod folder is read here, once), then the read-only scan off
    /// it. Without a location record only a first data root is recorded.
    /// </summary>
    private void CheckAndScan(StorageLocationRun storage, string root, bool separateCopy, bool again)
    {
        Volatile.Write(ref scanned, null);
        handCopyRoot = null;
        if (Busy || storage.Switching)
        {
            locationMessage = "Wait until the current storage step has finished.";
            return;
        }
        if (!storage.HasLocationRecord())
        {
            locationMessage = storage.ChooseFirstRoot(root) ?? "Recorded: this data root is set up at the next reload (every check runs then).";
            return;
        }
        var modFolder = storage.ModFolder();
        if (storage.CheckRoot(root, modFolder, separateCopy, out var isHandCopy) is { } refusal)
        {
            if (isHandCopy && !separateCopy)
                handCopyRoot = root;
            locationMessage = Sentence(refusal);
            return;
        }
        var serial = Interlocked.Increment(ref scanSerial);
        scanning = Background(storage, again ? "The scan was older than 2 minutes; scanning " + root + " again (read only)..." : "Scanning " + root + " (read only)...",
            token =>
            {
                var scan = storage.ScanRoot(root, token);
                // A cancelled scan is shown as incomplete (it says so); the owner may scan again. A dropped scan is not shown.
                // The serial is checked again on the framework thread before the result is used (DrawScanned).
                if (Volatile.Read(ref scanSerial) == serial)
                    Volatile.Write(ref scanned, new ScannedRoot(root, separateCopy, scan, serial));
                return Task.FromResult(string.Empty);
            });
    }

    /// <summary>Drops a scan result not acted on yet, and cancels a scan still running (never a switch).</summary>
    private void DropPendingScan()
    {
        Interlocked.Increment(ref scanSerial);
        Volatile.Write(ref scanned, null);
        if (scanning && Busy && busyCancel is { IsCancellationRequested: false } running)
            running.Cancel();
    }

    /// <summary>
    /// The scan's result, once the scan has ended: a plain result switches at
    /// once; any other is shown with its confirmation. A scan older than 2
    /// minutes runs again before a confirmed switch.
    /// </summary>
    private void DrawScanned(StorageLocationRun storage)
    {
        if (Busy || Volatile.Read(ref scanned) is not { } found)
            return;
        // A result written just after a drop (its serial is no longer current) is never used.
        if (found.Serial != Volatile.Read(ref scanSerial))
        {
            Volatile.Write(ref scanned, null);
            return;
        }
        if (StorageRootDraft.SwitchesWithoutAsking(found.Scan, DateTime.UtcNow))
        {
            Switch(storage, found);
            return;
        }
        using var block = ImRaii.PushId("scanned");
        ImGui.TextColored(Waiting, "Use " + found.Root + " as the data root? The scan found something to check first:");
        ImGui.TextDisabled(found.Scan.Describe());
        ImGui.TextDisabled(found.Scan.WillBeMode == StorageRootMode.HandsOff ? HandsOffNote : ManagedNote);
        // A managed root over its limit (or not known to be within it) is trimmed right after the switch.
        if (StorageRootDraft.TrimNote(found.Scan) is { } trim)
            ImGui.TextColored(Waiting, trim);
        if (found.SeparateCopy)
            ImGui.TextDisabled(SeparateCopyNote);
        if (ImGui.Button("Use this folder##storage-confirm-switch"))
        {
            if (DateTime.UtcNow - found.Scan.FinishedUtc > StorageRootDraft.ScanAge)
                CheckAndScan(storage, found.Root, found.SeparateCopy, again: true);
            else
                Switch(storage, found);
        }
        ImGui.SameLine();
        if (ImGui.Button("Cancel##storage-confirm-switch"))
            Volatile.Write(ref scanned, null);
    }

    /// <summary>Step 4 onwards, off the framework thread (<see cref="StorageLocationRun.SwitchAsync"/>).</summary>
    private void Switch(StorageLocationRun storage, ScannedRoot found)
    {
        Volatile.Write(ref scanned, null);
        if (Busy || storage.Switching)
        {
            locationMessage = "Wait until the current storage step has finished.";
            return;
        }
        var modFolder = storage.ModFolder();
        var handsOff = found.Scan.WillBeMode == StorageRootMode.HandsOff;
        Background(storage, "Changing the data root to " + found.Root + "...", async token =>
            await storage.SwitchAsync(found.Root, found.Scan.WillBeMode, found.SeparateCopy, modFolder, token).ConfigureAwait(false)
                is { } refusal
                ? "The data root was not changed. " + Sentence(refusal)
                : StorageRootDraft.Switched(found.Root, handsOff));
    }

    /// <summary>A leftover redirect record of an earlier test build: shown, never applied, with "Use this folder" and "Dismiss".</summary>
    private void DrawLeftoverRedirect(StorageLocationRun storage)
    {
        var (present, root) = storage.LeftoverRedirect();
        if (!present)
            return;
        ImGui.TextColored(Waiting, "A data root was chosen by an earlier test build" + (root is null ? string.Empty : ": " + root) +
            ". It is not applied; this build changes the data root at once instead.");
        if (root is not null)
        {
            if (ImGui.Button("Use this folder##storage-leftover"))
                CheckAndScan(storage, root, separateCopy: false, again: false);
            ImGui.SameLine();
        }
        if (ImGui.Button("Dismiss##storage-leftover"))
            locationMessage = storage.DismissRedirect() ? "Dismissed; nothing else was changed." : "It could not be dismissed.";
    }

    /// <summary>
    /// Advanced. The data root's mode, the explicit actions
    /// (each destructive action asks for
    /// confirmation first and runs as one storage operation off the
    /// framework thread), "Copy my saved looks here" and the old downloads.
    /// </summary>
    private void DrawAdvanced(StorageLocationRun storage)
    {
        if (storage.Sessions.Current is { } session)
        {
            var handsOff = session.Cache.Mode == AppearanceCacheMode.HandsOff;
            ImGui.TextDisabled(handsOff ? "Mode: hands-off." : "Mode: managed.");
            HumanLookControls.Info(handsOff ? HandsOffNote : ManagedNote);
            Confirmed(storage, "clear-unused", "Clear unused downloads", "Removes downloaded files that no shown actor uses. Saved looks are not touched.",
                storage.ClearUnusedDownloadsAsync);
            ImGui.SameLine();
            Confirmed(storage, "remove-damaged", "Remove damaged downloads", "Removes the downloads that failed their check here. Saved looks are not touched.",
                storage.RemoveDamagedDownloadsAsync);
            Confirmed(storage, "remove-temporary", "Remove leftover temporary files",
                "Removes only files with RSC's own temporary names in the download and saved-look folders; any other file there is kept.",
                storage.RemoveLeftoverTemporaryFilesAsync);
            if (handsOff && session.Root is not null)
                Confirmed(storage, "manage", "Let RSC manage this data root",
                    $"RSC then keeps the downloads within their limit on its own. Now up to {AppearanceCaptureText.Size(storage.BytesAboveLimit)} of downloads " +
                    "above the limit are removed, and damaged downloads are removed. Saved looks are not touched.",
                    storage.ManageRootAsync);
            if (session.Refusals.StaleRetention)
                Confirmed(storage, "stale-retention", "Clear the stale retention record",
                    "The game process it names has ended. Only that record is removed; spawn and capture are then checked again.",
                    storage.ClearStaleRetentionAsync);
        }
        if (storage.Ready)
        {
            ImGui.Spacing();
            using (ImRaii.Disabled(Busy || storage.Switching))
            {
                if (ImGui.Button("Copy my saved looks here"))
                    locationMessage = storage.Choose(draft.Text) ?? "Recorded: saved looks are copied there when the plugin next loads.";
            }
            HumanLookControls.Info(CopyNote);
        }
        DrawOldDownloads(storage);
    }

    /// <summary>One explicit action: its button, then its confirmation (what it does), then the action in the background.</summary>
    private void Confirmed(StorageLocationRun storage, string key, string label, string explanation, Func<CancellationToken, Task<string>> action)
    {
        using var row = ImRaii.PushId("action-" + key);
        if (confirming != key)
        {
            if (ImGui.Button(label))
                confirming = key;
            return;
        }
        ImGui.TextDisabled(UiText.RootScope(storage.ActiveRoot) + ": " + explanation);
        if (ImGui.Button("Confirm: " + label))
        {
            confirming = null;
            Background(storage, label + "...", action);
        }
        ImGui.SameLine();
        if (ImGui.Button("Cancel"))
            confirming = null;
    }

    private bool Busy => busy is { IsCompleted: false };

    /// <summary>
    /// Runs one scan, change or action off the framework thread; its result
    /// line is shown when it has ended. Cancel (shown while it runs) and the
    /// unload cancel it: a scan stops and says it is incomplete, an action or
    /// a change still waiting is refused, and a change past its commit finishes.
    /// </summary>
    /// <returns>Whether the step started.</returns>
    private bool Background(StorageLocationRun storage, string label, Func<CancellationToken, Task<string>> work)
    {
        if (Busy)
        {
            locationMessage = "Wait until the current storage step has finished.";
            return false;
        }
        scanning = false;
        locationMessage = label;
        busyCancel?.Dispose();
        var cancel = busyCancel = CancellationTokenSource.CreateLinkedTokenSource(storage.Stopping);
        busy = Task.Run(async () =>
        {
            string said;
            try
            {
                said = await work(cancel.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                said = "Cancelled; nothing more was changed.";
            }
            catch (Exception exception) when (exception is not OutOfMemoryException)
            {
                // Log only the exception type. Messages may expose local paths.
                said = $"That step stopped unexpectedly ({exception.GetType().Name}).";
            }
            Volatile.Write(ref finished, said);
        });
        return true;
    }

    /// <summary>On the framework thread: the ended step's line replaces its waiting line (an empty line clears it).</summary>
    private void TakeFinished()
    {
        if (busy is not { IsCompleted: true })
            return;
        busy = null;
        scanning = false;
        busyCancel?.Dispose();
        busyCancel = null;
        var said = Interlocked.Exchange(ref finished, null);
        locationMessage = string.IsNullOrEmpty(said) ? null : said;
    }

    private static string DescribeRefresh((AppearanceCacheRebuild? Rebuild, StorageScanResult? Scan, string? Refusal) result)
    {
        if (result.Refusal is { } refusal)
            return Sentence(refusal);
        var parts = new List<string>();
        if (result.Rebuild is { } rebuild)
            parts.Add(rebuild.Complete
                ? $"Downloads recounted: {rebuild.Usage.Entries} file(s), {AppearanceCaptureText.Size(rebuild.Usage.TotalBytes)}."
                : "The downloads could not be recounted completely; new downloads are refused until a complete recount (press Scan/Refresh again).");
        if (result.Scan is { } scan)
            parts.Add(scan.Describe());
        parts.Add("Nothing was deleted. The saved-look list is read again when Appearances is next shown.");
        return string.Join(" ", parts);
    }

    /// <summary>A refusal as a sentence: a capital first letter and a final full stop.</summary>
    private static string Sentence(string text)
    {
        if (text.Length == 0)
            return text;
        var sentence = char.ToUpperInvariant(text[0]) + text[1..];
        return sentence.EndsWith('.') ? sentence : sentence + ".";
    }

    private sealed record ScannedRoot(string Root, bool SeparateCopy, StorageScanResult Scan, int Serial);

    /// <summary>What this load could not use, with its offer. A take-over needs a confirmation.</summary>
    private void DrawRootIssue(StorageLocationRun storage, StorageRootIssue? issue)
    {
        if (issue is null)
            return;
        ImGui.TextColored(Waiting, $"The data root {issue.Root} could not be used: {issue.Reason}.");
        switch (issue.Offer)
        {
            case StorageRootOffer.TryAgain:
                if (ImGui.Button("Try again"))
                    locationMessage = storage.TryFirstLoadAgain() ?? "Recorded: the next reload tries again (three more attempts).";
                break;
            case StorageRootOffer.TakeOver:
                ImGui.TextDisabled(TakeOverNote);
                if (confirming != "take-over")
                {
                    if (ImGui.Button("Take over this data root"))
                        confirming = "take-over";
                }
                else
                {
                    if (ImGui.Button("Confirm take-over"))
                    {
                        confirming = null;
                        locationMessage = storage.TakeOver(issue.Root) ?? "This installation now owns the data root; reload to use it.";
                    }
                    ImGui.SameLine();
                    if (ImGui.Button("Cancel##take-over"))
                        confirming = null;
                }
                break;
        }
        if (issue.Offer is StorageRootOffer.ChooseRoot or StorageRootOffer.TakeOver)
            ImGui.TextDisabled("Or choose another folder in Root directory above.");
    }

    /// <summary>Unfinished setup folders are kept and listed; removal only with every proof, after a confirmation.</summary>
    private void DrawSetupFolders(StorageLocationRun storage)
    {
        var folders = storage.SetupFolders();
        if (folders.Count == 0)
            return;
        ImGui.TextDisabled("Unfinished setup folders (kept; nothing removes them automatically):");
        foreach (var (staging, refusal) in folders)
        {
            using var row = ImRaii.PushId("setup-" + staging);
            ImGui.TextUnformatted("  " + staging);
            if (refusal is not null)
            {
                ImGui.TextDisabled("  Listed only: " + refusal + ".");
                continue;
            }
            ImGui.SameLine();
            var key = "remove-" + staging;
            if (confirming != key)
            {
                if (ImGui.Button("Remove unfinished setup folder"))
                    confirming = key;
            }
            else
            {
                if (ImGui.Button("Confirm removal"))
                {
                    confirming = null;
                    locationMessage = storage.RemoveSetupFolder(staging) ?? "The unfinished setup folder was removed.";
                }
                ImGui.SameLine();
                if (ImGui.Button("Cancel"))
                    confirming = null;
            }
        }
    }

    /// <summary>
    /// The setting with its info
    /// marker, the upgrade notice, the status line, a STOP and its way out
    /// and Stop decompression stay visible; the last results, Check stored
    /// files and Decompress stored files are under Details.
    /// </summary>
    private void DrawCompression(PluginConnection connection)
    {
        var storage = connection.Storage;
        ImGui.TextUnformatted(CompressionTitle);
        // The checkbox shows the preference authority's value, or the owner's choice while it is not saved
        // yet; the configuration's copy is never read here. Saving, applying and waiting are the status lines' own.
        var preference = storage.PreferenceView;
        var pending = storage.PreferenceCache.Pending;
        var compressNew = pending ?? preference.On;
        var firstChoice = pending is null && !preference.Available &&
            preference.Repair == StoragePreferenceRepair.Wait && preference.Reason == StoragePreferences.NotSetUpReason;
        if (pending is null && preference.Repair == StoragePreferenceRepair.ByHand)
        {
            // Implementation note 3: choosing On or Off cannot repair a link or a folder, so no checkbox is offered for it.
            ImGui.TextDisabled("Compress RSC files: unavailable");
        }
        else if (firstChoice)
        {
            ImGui.TextUnformatted("Compress new RSC files?");
            ImGui.SameLine();
            if (ImGui.SmallButton("On##compression")) { connection.SetCompressNewFiles(true); compressionMessage = null; }
            ImGui.SameLine();
            if (ImGui.SmallButton("Off##compression")) { connection.SetCompressNewFiles(false); compressionMessage = null; }
        }
        else if (ImGui.Checkbox("Compress RSC files##storage-compress-new", ref compressNew))
        {
            connection.SetCompressNewFiles(compressNew);
            compressionMessage = null;
        }
        // The explanation is a word-wrapped tooltip on a small info marker.
        HumanLookControls.Info(CompressionNote);
        if (firstChoice)
            ImGui.TextDisabled("Optional. You can change this later.");
        else if (StoragePreferenceCache.Line(preference, pending, storage.PreferenceCache.Waiting) is { } preferenceLine)
            ImGui.TextColored(Waiting, preferenceLine);
        if (storage.NeedsUpgradeConfirmation())
        {
            ImGui.TextColored(Waiting, UpgradeNotice);
            if (ImGui.Button("Compress existing files"))
                compressionMessage = storage.ConfirmExistingFiles() ?? "Existing files are compressed in the background when RSC is idle.";
        }
        // The folder notes (a folder attribute not applied, and why) stay visible.
        foreach (var note in storage.FolderNotes)
            ImGui.TextDisabled(note);
        if (storage.WorkText is { } status)
            ImGui.TextColored(Waiting, status);
        var state = storage.WorkState;
        if (state?.Stop is { } stop)
            DrawStop(connection, stop);
        if (storage.Ready && state is { Wanted: StorageWorkMode.Decompress } && ImGui.Button("Stop decompression"))
            compressionMessage = storage.StopDecompression() ?? "Decompression stops between files.";
        if (compressionMessage is { } said)
            ImGui.TextColored(Waiting, said);

        if (!ImGui.TreeNode("Details##storage-compression"))
            return;
        try
        {
            if (state?.LastResult is { } result)
            {
                ImGui.TextDisabled(result.Text);
                if (result.Files != 0)
                    ImGui.TextDisabled($"{result.Files} file(s): {AppearanceCaptureText.Size(result.LogicalBytes)}, on disk: {AppearanceCaptureText.Size(result.OnDiskBytes)}.");
            }
            if (state?.LastCheck is { } check)
                ImGui.TextDisabled("Last check: " + check.Text);
            if (!storage.Ready || state is null)
                return;
            if (state.CheckRequested)
                ImGui.TextDisabled("A check of stored files is waiting for an idle moment.");
            else if (ImGui.Button("Check stored files"))
                compressionMessage = storage.RequestCheck() ?? "Stored files are checked when RSC is idle.";
            if (state.Wanted == StorageWorkMode.Decompress || state.Stop is not null)
                return;
            if (confirming != "decompress")
            {
                if (ImGui.Button("Decompress stored files"))
                    confirming = "decompress";
                HumanLookControls.ItemTooltip(DecompressScope);
            }
            else
            {
                ImGui.TextDisabled(DecompressScope);
                if (ImGui.Button("Confirm decompression"))
                {
                    confirming = null;
                    // Queued at once; the status line says how it ends (nothing is claimed here).
                    compressionMessage = connection.DecompressStoredFiles();
                }
                ImGui.SameLine();
                if (ImGui.Button("Cancel##decompress"))
                    confirming = null;
            }
        }
        finally
        {
            ImGui.TreePop();
        }
    }

    /// <summary>
    /// The STOP, what it names, and its way out. A hash STOP is
    /// cleared by a check that finds every file matching; an interrupt STOP
    /// only by "Remove these saved looks" or the owner's reset, each confirmed.
    /// </summary>
    private void DrawStop(PluginConnection connection, StorageStopMarker stop)
    {
        var storage = connection.Storage;
        ImGui.TextColored(Waiting, stop.Text);
        // The historical summary is bounded. Confirmation shows every current entry.
        if (stop.SavedLooks.Count != 0)
            ImGui.TextDisabled("Saved looks when work stopped: " + UiText.Names(stop.SavedLooks) + ".");
        if (stop.InCache)
            ImGui.TextDisabled("The download cache also holds this file; the cache removes a file it proves damaged and downloads it again.");
        if (stop.SavedLooks.Count != 0)
        {
            if (confirming != "remove-looks")
            {
                if (ImGui.Button("Remove these saved looks"))
                {
                    confirming = "remove-looks";
                    removalPreview = connection.PreviewStopLooks(stop);
                }
            }
            else if (removalPreview is { IsCompleted: false })
                ImGui.TextDisabled("Checking the current saved looks...");
            else if (removalPreview is { IsCompletedSuccessfully: true, Result: { } preview } &&
                     StorageCompressionStates.SameStop(preview.Stop, stop))
            {
                ImGui.TextWrapped($"Remove {preview.Targets.Count} saved look(s) from this PC? Shared files still in use are kept.");
                ImGui.PushTextWrapPos(0f);
                foreach (var item in preview.Targets)
                    ImGui.TextUnformatted($"{item.Label} ({item.EntryId:N})");
                ImGui.PopTextWrapPos();
                if (ImGui.Button("Confirm removal##looks"))
                {
                    confirming = null;
                    removalPreview = null;
                    connection.RemoveStopLooks(preview);
                    compressionMessage = "Checking the confirmed list. See the plugin log for the removal result.";
                }
                ImGui.SameLine();
                if (ImGui.Button("Cancel##looks"))
                {
                    confirming = null;
                    removalPreview = null;
                }
            }
            else
            {
                _ = removalPreview?.Exception;
                confirming = null;
                removalPreview = null;
                compressionMessage = "No current list could be confirmed. Nothing was removed.";
            }
        }
        if (stop.Kind == StorageStopKind.Interrupt)
        {
            if (confirming != "reset")
            {
                ImGui.SameLine();
                if (ImGui.Button("Reset this stop"))
                    confirming = "reset";
            }
            else
            {
                ImGui.TextDisabled("A reset lets the work try this file again; if it interrupts the work three more times, it stops again.");
                if (ImGui.Button("Confirm reset"))
                {
                    confirming = null;
                    compressionMessage = storage.ResetInterrupt() ?? "The stop was reset.";
                }
                ImGui.SameLine();
                if (ImGui.Button("Cancel##reset"))
                    confirming = null;
            }
        }
    }

    /// <summary>The old download caches and "Clear old downloads", carried out at the next load.</summary>
    private void DrawOldDownloads(StorageLocationRun storage)
    {
        if (!storage.Ready)
            return;
        var old = storage.OldDownloads().Where(entry => entry.Bytes is > 0).ToList();
        var pending = storage.ClearDownloadsPending;
        if (old.Count == 0 && pending is null)
            return;
        ImGui.Spacing();
        ImGui.TextUnformatted("Old downloads");
        if (pending is not null)
        {
            ImGui.TextUnformatted("At the next load: clear the old downloads at " + (pending.Root ?? OlderDefault) + ".");
            if (ImGui.Button("Withdraw##clear-downloads"))
                locationMessage = storage.WithdrawClearDownloads() ? "The request was withdrawn." : "The request could not be withdrawn.";
        }
        foreach (var (location, bytes) in old)
        {
            using var row = ImRaii.PushId("old-" + location.CatalogueId + (location.Root ?? "-"));
            ImGui.TextUnformatted($"  {location.Root ?? OlderDefault}: {AppearanceCaptureText.Size(bytes ?? 0)}");
            if (location.Root is null)
                ImGui.Checkbox("No RSyncStageCraft build older than S1 is installed##older", ref noOlderBuild);
            ImGui.SameLine();
            var key = "clear-" + location.CatalogueId + (location.Root ?? "-");
            if (confirming != key)
            {
                if (ImGui.Button("Clear old downloads"))
                    confirming = key;
            }
            else
            {
                if (ImGui.Button("Confirm clearing"))
                {
                    confirming = null;
                    locationMessage = storage.RequestClearDownloads(location, location.Root is null && noOlderBuild) ??
                        "Recorded: the old downloads are cleared when the plugin next loads.";
                }
                ImGui.SameLine();
                if (ImGui.Button("Cancel##clear"))
                    confirming = null;
            }
        }
    }

    /// <summary>Opens the folder in the system's file browser. Nothing in it is read or changed.</summary>
    private void OpenFolder(string label, string path)
    {
        if (!ImGui.Button(label))
            return;
        message = OpenFolder(path);
    }

    internal static string? OpenFolder(string path)
    {
        if (!Directory.Exists(path))
            return "That folder does not exist yet. Save a file there first.";
        try
        {
            using var opened = Process.Start(new ProcessStartInfo { FileName = path, UseShellExecute = true });
            return null;
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            return $"The folder could not be opened ({exception.GetType().Name}).";
        }
    }
}
