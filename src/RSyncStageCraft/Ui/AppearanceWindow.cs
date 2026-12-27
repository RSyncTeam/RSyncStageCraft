using System.Collections.Concurrent;
using System.Globalization;
using System.Numerics;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface.Utility.Raii;
using RSyncStageCraft.Core.Appearance;
using RSyncStageCraft.Core.Protocol;
using RSyncStageCraft.Core.Actors.Humans;

namespace RSyncStageCraft.Ui;

/// <summary>
/// Manages saved and shared looks. Only owners may change catalogue entries. Moving an entry changes only its
/// folder label. An empty label clears it without moving files or changing publication.
/// <para>Operations run serially off the draw thread. Only <see cref="ProcessCompletions"/> applies results
/// to the UI, on the draw thread. Entering this tab refreshes the list. Leaving it does not cancel ongoing
/// work.</para>
/// <para>The tab never applies a look to a character or writes to the Glamourer design library.</para>
/// </summary>
internal sealed class AppearanceWindow
{
    private static readonly Vector4 Good = new(0.45f, 0.85f, 0.45f, 1f);
    private static readonly Vector4 Waiting = new(0.95f, 0.8f, 0.35f, 1f);
    private static readonly Vector4 Bad = new(0.95f, 0.45f, 0.4f, 1f);

    private readonly PluginConnection connection;
    private readonly Action<string>? log;
    // The human-look controls, separated from the removed debug test panel.
    private readonly HumanLookControls humanLooks = new();
    private readonly AppearanceLibraryPanel library = new();
    // Each listed bundle's manifest format (immutable per bundle id), read with AllowHumanPackages.
    private readonly Dictionary<ContentHash, int> formats = [];
    // The HV-6 run's count of ended uploads last seen (null until first seen).
    private int? uploadsSeen;
    private readonly ConcurrentQueue<Action> completions = new();
    private readonly Dictionary<ContentHash, int> fileCounts = [];
    private readonly Dictionary<ContentHash, string> renameDrafts = [];
    // Each own entry's folder box while it differs from the entry's folder, the lists' name searches,
    // and Shared looks' folder filter (null: all folders; empty: entries with no folder).
    private readonly Dictionary<ContentHash, string> folderDrafts = [];
    private readonly MainWindowNavigation navigation;
    private readonly SceneSearch mineSearch = new();
    private readonly SceneSearch othersSearch = new();
    private bool showOthers;
    private bool currentList;
    private bool suppressOldResult;
    private string? folderFilter;
    // One selection per catalogue, by bundle id; details and actions are drawn outside the list.
    private ContentHash? selectedMine;
    private ContentHash? selectedOther;
    // The last result line; a later successful load clears one it superseded.
    private readonly AppearanceWindowMessage message = new();
    private AppearanceUsage? usage;
    private IReadOnlyList<AppearanceBundleSummary> bundles = [];
    private CancellationTokenSource? operation;
    private string? busyLabel;
    private readonly LookDeletion deletion = new();
    private bool refreshAfter;

    internal AppearanceWindow(PluginConnection connection, MainWindowNavigation navigation, Action<string>? log = null)
    {
        this.navigation = navigation;
        this.connection = connection;
        this.log = log;
    }

    private bool Busy => busyLabel is not null;

    internal const string ServerStorageNote =
        "Your space in the connected server's appearance catalogue. Storage on this PC (saved looks and the download cache) " +
        "is shown in Settings, under Storage.";
    internal const string MoveNote =
        "Sets this entry's folder on the server; an empty folder removes it from its folder. Only the folder changes: its name, description, " +
        "publication and files stay as they are. A folder is a label: nothing is moved on disk.";

    /// <summary>
    /// Applies finished operations. The main window calls this every frame
    /// while it is open, whichever tab is shown, as the Appearances window's
    /// own draw did while it was open.
    /// </summary>
    internal void ProcessCompletions()
    {
        library.ObserveFolders(connection);
        if (connection.HumanLooks.Observe(connection.Service.SelfUserId, connection.Service.SessionSerial))
        {
            Disarm();
            SelectMine(null);
            selectedOther = null;
            showOthers = false;
            mineSearch.Clear();
            othersSearch.Clear();
            folderFilter = null;
            currentList = false;
            suppressOldResult = true;
            bundles = [];
            usage = null;
            formats.Clear();
            fileCounts.Clear();
            message.Set(null);
        }
        while (completions.TryDequeue(out var completion))
            completion();
    }

    /// <summary>The tab was entered, or the main window opened on it.</summary>
    internal void Entered()
    {
        ProcessCompletions();
        // This refresh also covers uploads that completed while the tab was hidden.
        if (connection.HumanShared is { } run)
        {
            var ended = run.UploadsEnded;
            if (uploadsSeen is { } previous && previous != ended)
                suppressOldResult = false;
            uploadsSeen = ended;
        }
        library.Enter(connection.HumanAppearanceDebug);
    }

    internal void Draw()
    {
        library.Draw(connection, connection.HumanAppearanceDebug);
    }

    internal void DrawUsageOnly()
    {
        if(!connection.Service.Status.IsConnected || connection.Appearance is not { } authoring) return;
        using var disabled=ImRaii.Disabled(Busy);
        if(ImGui.Button("View server usage"))
        {
            usage=null;
            Run(authoring,"Checking server usage",ct=>authoring.Client.GetUsageAsync(ct),result=>
            {
                usage=result.Usage;
                if(result.Usage==null) message.Set(result.Result.Message);
            });
        }
        if(usage is { } current)
        {
            ImGui.TextWrapped($"{AppearanceCaptureText.Size(current.UsedBytes)} of {AppearanceCaptureText.Size(current.QuotaBytes)} on server · {current.Entries} of {current.EntryLimit} looks");
            PanelWidgets.Usage("##server",current.UsedBytes,current.QuotaBytes);
        }
        else if(Busy) ImGui.TextDisabled("Checking server usage...");
        else if(message.Text is { } text) ImGui.TextWrapped(text);
    }

    private void DrawLegacyCatalogue()
    {
        ProcessCompletions();
        if (connection.Appearance is not { } authoring)
        {
            ImGui.TextColored(Bad, "Appearances are unavailable: the appearance cache folder could not be prepared.");
            return;
        }

        // Not being connected is shown by the main window's banner.
        var self = connection.Service.SelfUserId;
        if (busyLabel is { } label)
        {
            ImGui.TextColored(Waiting, label);
            ImGui.SameLine();
            if (ImGui.Button("Cancel"))
                operation?.Cancel();
        }
        if (message.Text is { } text)
            ImGui.TextWrapped(text);

        // The busy line and the last result stay above both subtabs.
        using (var bar = ImRaii.TabBar("##appearance-subtabs"))
        {
            if (bar.Success)
            {
                using (var saved = ImRaii.TabItem("Saved looks"))
                {
                    // The human looks (save, upload, then publish and choose in Shared looks).
                    if (saved.Success && !navigation.OpenSharedLooks)
                    {
                        deletion.Disarm();
                        DrawTransferStatus(showShortcut: true);
                        humanLooks.Draw(connection);
                    }
                }
                using (var shared = ImRaii.TabItem("Shared looks", navigation.OpenSharedLooks ? ImGuiTabItemFlags.SetSelected : ImGuiTabItemFlags.None))
                {
                    // The older capture controls are retired in both builds; existing entries are still listed.
                    if (shared.Success)
                    {
                        navigation.OpenSharedLooks = false;
                        DrawTransferStatus(showShortcut: false);
                        humanLooks.Disarm();
                        DrawUsage();
                        ImGui.Spacing();
                        ImGui.Separator();
                        DrawEntries(authoring, self);
                    }
                }
            }
        }
        // Whichever subtab is shown: an ended upload still reloads the list.
        RefreshAfterHumanUpload();
    }

    /// <summary>
    /// Once each time an upload (Upload &amp; Publish, or the console's upload) ends, its outcome is shown and the
    /// list is reloaded (after the running operation, if any), so the entry
    /// and its current state appear (Publish when it is private). Nothing else is sent.
    /// </summary>
    private void RefreshAfterHumanUpload()
    {
        if (connection.HumanShared is not { } run)
            return;
        var ended = run.UploadsEnded;
        if (uploadsSeen is not { } seen)
        {
            uploadsSeen = ended;
            return;
        }
        if (ended == seen)
            return;
        uploadsSeen = ended;
        suppressOldResult = false;
        if (Busy)
            refreshAfter = true;
        else
            Refresh(afterOperation: true);
    }

    /// <summary>The main window closed: finished operations are applied; nothing else changes.</summary>
    internal void MainWindowClosed()
    {
        Disarm();
        ProcessCompletions();
    }

    internal void Disarm()
    {
        library.Disarm();
        deletion.Disarm();
        humanLooks.Disarm();
    }

    private bool LiveList => currentList && !Busy &&
        HumanUploadGate.Refusal(connection.Service.Status.State, connection.Service.SelfUserId) is null;

    private void DrawTransferStatus(bool showShortcut)
    {
        if (connection.HumanShared is not { } run)
            return;
        var upload = run.Upload;
        if (upload.Stage is { } stage)
        {
            ImGui.TextWrapped(stage.Text);
            if (stage.Stage == HumanLookUploadStage.UploadingFiles && stage.FileFraction is { } fraction)
                ImGui.ProgressBar((float)fraction, new Vector2(-1, 0), $"{(int)Math.Floor(fraction * 100)} %");
            return;
        }
        if (upload.Last is not { } last || (suppressOldResult && run.PublishedLook is null))
            return;
        if (run.PublishedLook is { } receipt)
        {
            if (receipt.Owner != connection.Service.SelfUserId || receipt.Session != connection.Service.SessionSerial)
                return;
            if (LiveList && PublishedHere(receipt, bundles) && receipt.Resolve(connection.HumanLooks, connection.Service.SelfUserId, connection.Service.SessionSerial) is { } look)
            {
                ImGui.TextWrapped($"Published “{HumanLookChoice.Name(look)}” · {receipt.Id.Value[..8]}");
                if (showShortcut)
                {
                    using var id = ImRaii.PushId("uploaded");
                    DrawHandoff(receipt);
                }
                return;
            }
            ImGui.TextWrapped("Upload and publication confirmed. Check Shared looks for current availability.");
        }
        else
            ImGui.TextWrapped(UiText.LookMessage(last));
    }

    internal static bool PublishedHere(LookHandoff receipt, IReadOnlyList<AppearanceBundleSummary> entries) =>
        VisibleBundle(entries, receipt.Id) is { Published: true } bundle && bundle.Owner == receipt.Owner.Value;

    private void DrawHandoff(LookHandoff receipt)
    {
        if (ImGui.Button("Use in Actors"))
        {
            if (!LiveList || !PublishedHere(receipt, bundles) ||
                !receipt.Open(connection.HumanLooks, connection.Service.SelfUserId, connection.Service.SessionSerial, navigation))
                message.Set("This look is unavailable. Refresh Shared looks to check its status.", superseded: true);
        }
        HumanLookControls.ItemTooltip("Selects this published look in Actors. Press Place human there to place it.");
    }

    private void DrawUsage()
    {
        using var disabled = ImRaii.Disabled(Busy);
        if (ImGui.Button("Refresh"))
            Refresh();
        HumanLookControls.Info(ServerStorageNote);
        if (usage is { } current)
        {
            ImGui.TextWrapped($"Server storage · {AppearanceCaptureText.Size(current.UsedBytes)} / {AppearanceCaptureText.Size(current.QuotaBytes)} · " +
                $"{current.Entries} / {current.EntryLimit} entries");
            PanelWidgets.Usage(string.Empty, current.UsedBytes, current.QuotaBytes);
        }
        else
            ImGui.TextDisabled(Busy ? "Reading server storage…" : "Server usage unavailable. Refresh to check again.");
    }

    private void DrawEntries(AppearanceAuthoring authoring, RscUserId? self)
    {
        var mine = bundles.Where(b => self is { } me && b.Owner == me.Value).ToList();
        var others = bundles.Where(b => self is { } me && b.Owner != me.Value && b.Published).ToList();
        if (ImGui.RadioButton($"Mine ({mine.Count})###mine", !showOthers))
            showOthers = false;
        ImGui.SameLine();
        if (ImGui.RadioButton($"Others ({others.Count})###others", showOthers))
            showOthers = true;
        if (UiText.NotCurrent(HumanUploadGate.Refusal(connection.Service.Status.State, self)) is { } stale)
            ImGui.TextWrapped(stale);
        if (!LiveList)
        {
            deletion.Disarm();
            if (!Busy && !currentList)
                ImGui.TextWrapped("Refresh to load the current list.");
            if (bundles.Count == 0)
                return;
        }
        var search = showOthers ? othersSearch : mineSearch;
        var source = showOthers ? others : mine;
        search.Draw(showOthers ? "others-search" : "mine-search", showOthers ? "Search other players’ looks" : "Search my looks");
        if (!showOthers)
            DrawFolderFilter(mine);
        else
            deletion.Disarm();

        var shown = source.Where(b => AppearanceListFilter.Matches(b.Name, search.Query) &&
            (showOthers || AppearanceListFilter.InFolder(b.Folder, folderFilter))).ToList();
        if (selectedMine is { } id && !mine.Any(b => b.BundleId == id))
            SelectMine(null);
        if (selectedOther is { } other && !others.Any(b => b.BundleId == other))
            selectedOther = null;
        if (shown.Count == 0)
        {
            deletion.Disarm();
            ImGui.TextDisabled(source.Count > 0 ? "No matches. Check search and folder filters."
                : showOthers ? "No published looks from other players." : "Upload & Publish in Saved looks adds your first entry.");
            return;
        }
        using (var list = ImRaii.Child(showOthers ? "##others-list" : "##mine-list", new Vector2(-1, ActorWindow.ListHeight(shown.Count)), true))
        {
            if (list.Success)
            {
                if (search.Changed)
                    ImGui.SetScrollY(0);
                VirtualList.Draw(shown.Count, UiText.Scaled(22), index =>
                {
                    var bundle = shown[index];
                    using var rowId = ImRaii.PushId(bundle.BundleId.Value);
                    var state = showOthers ? OwnerLabel(bundle) : bundle.Published ? "Published" : "Private";
                    var selected = showOthers ? selectedOther : selectedMine;
                    if (PanelWidgets.Row(selected == bundle.BundleId, Label(bundle), state, AppearanceCaptureText.Size(bundle.TotalBytes),
                            UiText.Scaled(22), $"{Label(bundle)} · {state} · {bundle.BundleId.Value[..8]} · {FolderText(bundle.Folder)}"))
                    {
                        if (showOthers)
                            selectedOther = bundle.BundleId;
                        else
                            SelectMine(bundle.BundleId);
                    }
                });
            }
        }
        var chosen = VisibleBundle(shown, showOthers ? selectedOther : selectedMine);
        deletion.Observe(chosen?.BundleId.Value);
        if (chosen is null || !LiveList)
        {
            deletion.Disarm();
            if (LiveList && (showOthers ? selectedOther : selectedMine) is not null)
                ImGui.TextDisabled("Selection hidden. Check search and folder filters.");
            return;
        }
        if (showOthers)
            DrawOtherDetails(chosen, self);
        else
            DrawOwnEntry(authoring, chosen);
    }

    internal static AppearanceBundleSummary? VisibleBundle(IReadOnlyList<AppearanceBundleSummary> shown, ContentHash? selected)
    {
        if (selected is null)
            return null;
        AppearanceBundleSummary? found = null;
        foreach (var item in shown)
        {
            if (item.BundleId != selected)
                continue;
            if (found is not null)
                return null;
            found = item;
        }
        return found;
    }

    /// <summary>
    /// One compact selectable row. Its ImGui identity is
    /// <paramref name="identity"/> (the bundle id), and its text is drawn
    /// literally, so a name or folder holding "##" is shown in full.
    /// </summary>
    private static bool Row(string identity, bool selected, string text)
    {
        using var id = ImRaii.PushId(identity);
        var pressed = ImGui.Selectable("##row", selected);
        ImGui.SameLine();
        ImGui.TextUnformatted(text);
        return pressed;
    }

    /// <summary>Changing (or losing) Shared looks' selection drops the drafts and an armed delete.</summary>
    private void SelectMine(ContentHash? bundleId)
    {
        if (selectedMine == bundleId)
            return;
        selectedMine = bundleId;
        deletion.Disarm();
        renameDrafts.Clear();
        folderDrafts.Clear();
    }

    /// <summary>Another member's entry, read-only.</summary>
    private void DrawOtherDetails(AppearanceBundleSummary bundle, RscUserId? self)
    {
        using var id = ImRaii.PushId("other-details");
        ImGui.Separator();
        ImGui.TextWrapped(Label(bundle));
        // Another member's human look is labelled as one (it is used for human actors).
        if (formats.ContainsKey(bundle.BundleId) && HumanRow(bundle, self).IsHumanLook)
        {
            PanelWidgets.NextButton(HumanLookCatalogue.Kind);
            ImGui.TextColored(Waiting, HumanLookCatalogue.Kind);
        }
        ImGui.TextDisabled($"by {OwnerLabel(bundle)} · {AppearanceCaptureText.Size(bundle.TotalBytes)} · " +
            $"created {bundle.CreatedAt.ToLocalTime().ToString("g", CultureInfo.CurrentCulture)} · {FolderText(bundle.Folder)}");
        if (bundle.Description.Length > 0)
        {
            ImGui.PushTextWrapPos(0f);
            ImGui.TextUnformatted(bundle.Description);
            ImGui.PopTextWrapPos();
        }
    }

    /// <summary>
    /// Shared looks' folder filter: all folders, no folder, or one
    /// folder in use (exactly as stored). A chosen folder that is no longer
    /// in use falls back to all folders. The combo is an arrow only
    /// and the current filter is drawn beside it literally; each folder row
    /// has its own index identity and literal text, so "##" is shown as typed.
    /// </summary>
    private void DrawFolderFilter(IReadOnlyList<AppearanceBundleSummary> mine)
    {
        var folders = AppearanceListFilter.Folders(mine.Select(bundle => bundle.Folder));
        if (folderFilter is { Length: > 0 } current && !folders.Contains(current, StringComparer.Ordinal))
            folderFilter = null;
        // A successful BeginCombo makes its popup the current window, so the options and EndCombo come
        // first, and the caption is drawn after them, back in the parent window.
        if (ImGui.BeginCombo("##mine-folder", string.Empty, ImGuiComboFlags.NoPreview))
        {
            if (Row("folder-all", folderFilter is null, "All folders"))
                folderFilter = null;
            if (Row("folder-none", folderFilter is { Length: 0 }, "No folder"))
                folderFilter = string.Empty;
            for (var index = 0; index < folders.Count; index++)
            {
                if (Row("folder-" + index.ToString(CultureInfo.InvariantCulture), folderFilter == folders[index], folders[index]))
                    folderFilter = folders[index];
            }
            ImGui.EndCombo();
        }
        ImGui.SameLine();
        ImGui.TextWrapped("Folder: " + (folderFilter is null ? "All folders" : folderFilter.Length == 0 ? "No folder" : folderFilter));
    }

    private static string FolderText(string? folder) => string.IsNullOrEmpty(folder) ? "no folder" : "folder " + folder;

    private void DrawOwnEntry(AppearanceAuthoring authoring, AppearanceBundleSummary bundle)
    {
        using var id = ImRaii.PushId(bundle.BundleId.Value);
        ImGui.Separator();
        ImGui.TextWrapped(Label(bundle));
        PanelWidgets.NextButton("Published to the group");
        if (bundle.Published)
            ImGui.TextColored(Good, "published to the group");
        else
            ImGui.TextDisabled("private");
        var human = HumanRow(bundle, connection.Service.SelfUserId);
        if (human.IsHumanLook)
        {
            PanelWidgets.NextButton(HumanLookCatalogue.Kind);
            ImGui.TextColored(Waiting, HumanLookCatalogue.Kind);
        }
        ImGui.TextDisabled($"{AppearanceCaptureText.Size(bundle.TotalBytes)} · created {bundle.CreatedAt.ToLocalTime().ToString("g", CultureInfo.CurrentCulture)} · " +
            FolderText(bundle.Folder));

        using var disabled = ImRaii.Disabled(Busy);
        if (human.IsHumanLook)
            DrawHumanLookOperations(authoring, human);
        else if (ImGui.Button(bundle.Published ? "Unpublish" : "Publish to the group"))
        {
            var published = !bundle.Published;
            Edit(authoring, published ? "Publishing..." : "Unpublishing...",
                token => authoring.Client.UpdateBundleAsync(bundle.BundleId, new AppearanceBundleEdit(Published: published), token),
                published ? "Published to the group." : "Unpublished. " + AppearanceCaptureText.UnpublishNotice);
        }

        if (!ImGui.CollapsingHeader("Manage server copy"))
        {
            deletion.Disarm();
            return;
        }
        if (!renameDrafts.TryGetValue(bundle.BundleId, out var draft))
            draft = bundle.Name;
        ImGui.SetNextItemWidth(UiText.Scaled(240));
        if (ImGui.InputText("##name", ref draft, 64))
            renameDrafts[bundle.BundleId] = draft;
        ImGui.SameLine();
        var renameBlock = UiText.RenameBlock(AppearanceAuthoring.IsValidName(draft), draft.Trim() == bundle.Name);
        using (ImRaii.Disabled(renameBlock is not null))
        {
            if (ImGui.Button("Rename"))
            {
                var name = draft.Trim();
                Edit(authoring, "Renaming...", token => authoring.Client.UpdateBundleAsync(bundle.BundleId, new AppearanceBundleEdit(Name: name), token), "Renamed.");
            }
        }
        if (renameBlock is not null)
            HumanLookControls.ItemTooltip(renameBlock);
        DrawMove(authoring, bundle);
        var usedHere = human.IsHumanLook && connection.HumanShared?.HostStatus.UsedHere(bundle.BundleId) == true;
        if (usedHere)
            deletion.Disarm();
        if (deletion.ArmedFor(bundle.BundleId.Value))
        {
            ImGui.TextWrapped(UiText.DeleteEntryQuestion(Label(bundle)));
            if (ImGui.Button("Confirm delete"))
            {
                deletion.Disarm();
                if (human.IsHumanLook)
                    Run(authoring, "Deleting...", token => HumanLookCatalogue.DeleteAsync(authoring.Client, bundle.BundleId, token),
                        result => HumanLookDone(result, "Deleted."));
                else
                    Edit(authoring, "Deleting...", token => authoring.Client.DeleteBundleAsync(bundle.BundleId, token), "Deleted.");
            }
            ImGui.SameLine();
            if (ImGui.Button("Cancel##server-delete"))
                deletion.Disarm();
        }
        else
        {
            using (ImRaii.Disabled(usedHere))
                if (ImGui.Button("Delete server copy") && !usedHere)
                    deletion.Arm(bundle.BundleId.Value);
            if (usedHere)
                HumanLookControls.ItemTooltip(UiText.UsedHere);
        }
    }

    /// <summary>
    /// The folder box and Move. Move sends only Folder (empty
    /// clears it), checked first by the server's recorded rule; the server
    /// checks again and its answer is shown as it is, with no retry.
    /// </summary>
    private void DrawMove(AppearanceAuthoring authoring, AppearanceBundleSummary bundle)
    {
        var stored = bundle.Folder ?? string.Empty;
        if (!folderDrafts.TryGetValue(bundle.BundleId, out var draft))
            draft = stored;
        ImGui.SetNextItemWidth(240);
        if (ImGui.InputTextWithHint("##folder", "Folder (empty: no folder)", ref draft, 256))
            folderDrafts[bundle.BundleId] = draft;
        ImGui.SameLine();
        var refusal = AppearanceFolderName.Refusal(draft);
        var unchanged = string.Equals(draft, stored, StringComparison.Ordinal);
        using (ImRaii.Disabled(refusal is not null || unchanged))
        {
            if (ImGui.Button("Move") && refusal is null && !unchanged)
            {
                var folder = draft;
                Edit(authoring, folder.Length == 0 ? "Removing from its folder..." : "Moving...",
                    token => authoring.Client.UpdateBundleAsync(bundle.BundleId, new AppearanceBundleEdit(Folder: folder), token),
                    folder.Length == 0 ? "Removed from its folder." : $"Moved to the folder \"{folder}\".");
            }
        }
        HumanLookControls.ItemTooltip(refusal is { } why ? "Move: " + why + "."
            : unchanged ? "Type a folder name (empty: no folder), then press Move. " + MoveNote
            : MoveNote);
        if (refusal is not null)
        {
            ImGui.SameLine();
            ImGui.TextColored(Waiting, refusal);
        }
    }

    /// <summary>
    /// An own human look's operations, each one request kind: Publish
    /// (only Published: true), Unpublish (only Published: false; the look
    /// stays), Delete (confirmed; the only delete). A 409 is shown as its
    /// reason and nothing is retried. Use in Actors only chooses the look.
    /// </summary>
    private void DrawHumanLookOperations(AppearanceAuthoring authoring, HumanLookRow human)
    {
        var bundle = human.Bundle;
        // A courtesy guard from the human host's last snapshot of this scene; the server's 409 decides elsewhere and in a race.
        var usedHere = connection.HumanShared?.HostStatus.UsedHere(bundle.BundleId) == true;
        if (!bundle.Published)
        {
            if (ImGui.Button("Publish"))
                Run(authoring, "Publishing...", token => HumanLookCatalogue.PublishAsync(authoring.Client, bundle.BundleId, token),
                    result => HumanLookDone(result, "Published to the group. It can now be placed from Actors."));
        }
        else
        {
            using (ImRaii.Disabled(usedHere))
            {
                if (ImGui.Button("Unpublish") && !usedHere)
                    Run(authoring, "Unpublishing...", token => HumanLookCatalogue.UnpublishAsync(authoring.Client, bundle.BundleId, token),
                        result => HumanLookDone(result, "Unpublished. The look stays in your catalogue, private."));
            }
            if (usedHere)
                HumanLookControls.ItemTooltip(UiText.UsedHere);
        }
        if (HumanLookSelection.CanUseInActors(human, connection.Service.SelfUserId) &&
            connection.Service.SelfUserId is { } user)
        {
            var handoff = new LookHandoff(bundle.BundleId, user, connection.Service.SessionSerial);
            if (handoff.Resolve(connection.HumanLooks, user, connection.Service.SessionSerial) is not null)
            {
                PanelWidgets.NextButton("Use in Actors");
                DrawHandoff(handoff);
            }
            else
                ImGui.TextDisabled("Refresh to check availability in Actors.");
        }
        if (usedHere)
            ImGui.TextColored(Waiting, HumanLookCatalogue.UsedHere);
    }

    internal static string TransferFeedback(AppearanceTransferResult result, string message) =>
        result.Status is AppearanceTransferStatus.ConnectionInterrupted or AppearanceTransferStatus.TimedOut or
            AppearanceTransferStatus.InvalidResponse or AppearanceTransferStatus.ServerError or AppearanceTransferStatus.Cancelled
            ? "The result is uncertain. Refresh Shared looks and check the entry before trying again."
            : message;

    private void HumanLookDone(AppearanceTransferResult result, string success)
    {
        message.Set(TransferFeedback(result, HumanLookCatalogue.Outcome(result, success)), superseded: !result.Succeeded);
        refreshAfter = true;
    }

    /// <summary>The bundle's classification from its recorded manifest format (unclassified while unread).</summary>
    private HumanLookRow HumanRow(AppearanceBundleSummary bundle, RscUserId? self) =>
        new(bundle, formats.TryGetValue(bundle.BundleId, out var format) ? format : null,
            self is { IsValid: true } me && bundle.Owner == me.Value);

    private string Label(AppearanceBundleSummary bundle)
    {
        var name = bundle.Name.Length > 0 ? bundle.Name : "(unnamed) " + bundle.BundleId.Value[..12];
        return fileCounts.TryGetValue(bundle.BundleId, out var files) && files == 0
            ? $"{name}  [{AppearanceCaptureText.StateOnlyLabel}]"
            : name;
    }

    private string OwnerLabel(AppearanceBundleSummary bundle) =>
        connection.Service.OwnerDisplayName(new RscUserId(bundle.Owner)) ?? bundle.Owner;

    private void Edit(AppearanceAuthoring authoring, string label, Func<CancellationToken, Task<AppearanceTransferResult>> action, string success) =>
        Run(authoring, label, action, result =>
        {
            message.Set(TransferFeedback(result, result.Succeeded ? success : result.Message), superseded: !result.Succeeded);
            refreshAfter = true;
        });

    /// <summary>
    /// Reloads usage and the entry list (and which entries carry files).
    /// A successful load clears a message it superseded (an earlier
    /// failed load's or a refused transfer's), unless it is the reload that
    /// follows that very operation (<paramref name="afterOperation"/>), whose result stays shown.
    /// </summary>
    private void Refresh(bool afterOperation = false)
    {
        if (Busy || connection.Appearance is not { } authoring)
            return;
        var known = fileCounts.Keys.ToHashSet();
        // The rows are applied for the account this load ran as, and only if no newer load was applied first.
        currentList = false;
        usage = null;
        deletion.Disarm();
        var lookTicket = connection.HumanLooks.BeginLoad();
        var loadedAs = connection.Service.SelfUserId;
        Run(authoring, "Loading appearances...", async token =>
        {
            var usageRead = await authoring.Client.GetUsageAsync(token).ConfigureAwait(false);
            var list = await authoring.Client.ListBundlesAsync(token).ConfigureAwait(false);
            var counts = new Dictionary<ContentHash, int>();
            var read = new Dictionary<ContentHash, int>();
            if (list.Result.Succeeded)
            {
                foreach (var bundle in list.Bundles.Where(bundle => !known.Contains(bundle.BundleId)))
                {
                    // Format-3 manifests are read too, only to classify human looks (the listing carries no format).
                    var manifest = await authoring.Client.GetManifestAsync(bundle.BundleId, token, AppearanceManifestReadOptions.AllowHumanPackages)
                        .ConfigureAwait(false);
                    if (manifest.Manifest is { } current)
                    {
                        counts[bundle.BundleId] = current.Files.Count;
                        read[bundle.BundleId] = current.FormatVersion;
                    }
                }
            }
            if (!list.Result.Succeeded && !token.IsCancellationRequested)
                connection.Notices.Post(PlayerEvent.Appearance);
            return (usageRead, list, counts, read);
        }, loaded =>
        {
            if (loaded.usageRead.Usage is { } current)
                usage = current;
            if (!loaded.list.Result.Succeeded)
            {
                message.Set(loaded.list.Result.Message, superseded: true);
                return;
            }
            bundles = loaded.list.Bundles;
            currentList = true;
            renameDrafts.Clear();
            folderDrafts.Clear();
            var present = bundles.Select(bundle => bundle.BundleId).ToHashSet();
            foreach (var stale in fileCounts.Keys.Where(id => !present.Contains(id)).ToList())
                fileCounts.Remove(stale);
            foreach (var (id, count) in loaded.counts)
                fileCounts[id] = count;
            foreach (var stale in formats.Keys.Where(id => !present.Contains(id)).ToList())
                formats.Remove(stale);
            foreach (var (id, format) in loaded.read)
                formats[id] = format;
            if (!afterOperation)
                message.LoadSucceeded();
            connection.HumanLooks.CompleteLoad(lookTicket, loadedAs, bundles.Select(bundle => HumanRow(bundle, loadedAs)).ToArray());
        }, keepMessage: true);
    }

    /// <summary>
    /// Runs one operation at a time off the framework thread; Cancel stops it.
    /// The completion is queued and applied on the draw thread.
    /// </summary>
    /// <param name="authoring">The instance captured while drawing. Pass it to <paramref name="action"/>
    /// so the operation uses the same session that was checked.</param>
    private void Run<T>(AppearanceAuthoring authoring, string label, Func<CancellationToken, Task<T>> action, Action<T> completed, bool keepMessage = false)
    {
        if (busyLabel is not null)
            return;
        busyLabel = label;
        var cancel = new CancellationTokenSource();
        operation = cancel;
        if (!keepMessage)
            message.Set(null);
        // The session this draw read, passed in with the action that uses it; the operation
        // runs only in that same session.
        var generation = connection.Storage.ListGeneration;
        var serial = connection.Service.SessionSerial;
        var account = connection.Service.SelfUserId;
        var captured = authoring;
        _ = Task.Run(async () =>
        {
            Action apply;
            try
            {
                // One top-level storage operation (it waits while a data root switch holds the latch).
                using var storage = await connection.EnterAppearanceAsync(captured, cancel.Token).ConfigureAwait(false);
                var result = await action(cancel.Token).ConfigureAwait(false);
                if (result is AppearanceTransferResult { Succeeded: false, Status: not AppearanceTransferStatus.Cancelled })
                    connection.Notices.Post(PlayerEvent.Appearance);
                apply = () => completed(result);
            }
            catch (OperationCanceledException)
            {
                apply = () => message.Set("Cancelled.");
            }
            catch (StorageSessionChangedException)
            {
                connection.Notices.Post(PlayerEvent.Storage);
                apply = () => message.Set("The data root changed while this started; nothing was sent. Try again.");
            }
            catch (Exception exception) when (exception is not OutOfMemoryException)
            {
                // Never the exception text (it could name a local path); its
                // type goes to the log.
                connection.Notices.Post(PlayerEvent.Appearance);
                var type = exception.GetType().Name;
                apply = () =>
                {
                    log?.Invoke($"RSC appearance operation \"{label}\" failed ({type}).");
                    message.Set(AppearanceOperationText.FailedText);
                };
            }
            completions.Enqueue(() =>
            {
                try
                {
                    if (serial == connection.Service.SessionSerial && account == connection.Service.SelfUserId &&
                        generation == connection.Storage.ListGeneration)
                        apply();
                    else
                        message.Set("The account, connection or storage changed. Check Shared looks before trying again.", superseded: true);
                }
                catch (Exception exception) when (exception is not OutOfMemoryException)
                {
                    connection.Notices.Post(PlayerEvent.Appearance);
                    log?.Invoke($"RSC appearance result could not be applied ({exception.GetType().Name}).");
                    message.Set(AppearanceOperationText.FailedText);
                }
                finally
                {
                    operation = null;
                    busyLabel = null;
                    cancel.Dispose();
                }
                // A change was made: reload the list once the operation is over.
                if (refreshAfter)
                {
                    refreshAfter = false;
                    Refresh(afterOperation: true);
                }
            });
        });
    }
}

/// <summary>
/// The Appearances tab's one result line. A message from a failed
/// load or a refused transfer is marked superseded-by-load: the next
/// successful load (other than the reload that follows that operation)
/// clears it. Any other result, and a current error, stays until replaced.
/// </summary>
internal sealed class AppearanceWindowMessage
{
    private bool supersededByLoad;

    internal string? Text { get; private set; }

    internal void Set(string? text, bool superseded = false)
    {
        Text = text;
        supersededByLoad = superseded && text is not null;
    }

    /// <summary>A load succeeded: a message it superseded is cleared.</summary>
    internal void LoadSucceeded()
    {
        if (!supersededByLoad)
            return;
        Text = null;
        supersededByLoad = false;
    }
}
