using System.Numerics;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface;
using Dalamud.Interface.Utility.Raii;
using RSyncStageCraft.Core.Actors.Humans;
using RSyncStageCraft.Core.Appearance;
using RSyncStageCraft.Core.Connection;

namespace RSyncStageCraft.Ui;

/// <summary>
/// Save captures the local player. Saving, listing, renaming and deleting stay local, even while connected.
/// Redraw sends one request without capturing or retrying.
/// <para>Capture includes the active normal Customize+ profile. Omit it only if the plugin or profile is
/// confirmed absent. Other read failures refuse the save. Upload uses the stored profile and never reads or
/// changes the current one.</para>
/// <para>Match a save result to the popup by ticket before closing it or selecting the new short ID. Clear a
/// filter that would hide the selection. Upload requires a signed-in, synchronized client. Publish only after
/// confirmation, then select the look without placing it.</para>
/// </summary>
internal sealed class HumanLookControls
{
    private static readonly Vector4 Waiting = new(0.95f, 0.8f, 0.35f, 1f);
    private static readonly Vector4 Bad = new(0.95f, 0.45f, 0.4f, 1f);

    private string lookLabel = "My human look";
    // The chosen saved look by its short id (its identity, kept across a rename), and the list's name search.
    private string selectedId = string.Empty;
    private readonly SceneSearch savedSearch = new();
    // The storage run's list generation last acted on (0: nothing asked yet).
    // Live data root: the list generation the shown list answers, and the automatic list asked for (its generation and
    // ListsDone when asked), retried at most once a second while refused.
    private int listSeen;
    // The list generation the chosen look belongs to.
    private int boundGeneration;
    private (int Generation, int Done)? listAsked;
    private long nextListTry;
    // The save this UI's popup started (0: none), that save's refusal shown in the popup, the last save's
    // result line (kept visible after the popup closes), and a request to close the popup on this frame.
    private long saveTicket;
    private string? saveRefusal;
    // A saved look whose reload failed (its short id, chosen once a list holds it), and the popup's note for it.
    private string? revealId;
    private string? saveNotice;
    private string? lastSave;
    // The last save's BC7 result (compact line, full summary on its marker); null without BC7.
    private AppearanceBc7Outcome? lastSaveBc7;
    private bool closeSavePopup;
    // The Save popup's option, for the next save only (cleared each time the popup opens; never remembered).
    private bool saveBc7;
    // The rename box's text while renaming, and the short id of the saved look whose delete is armed.
    private string? renameText;
    private readonly LookDeletion deletion = new();

    internal const string HumanLooksTitle = "Human looks";
    internal const string Intro =
        "A human look is your own character's modded appearance (Penumbra files and Glamourer state), optionally with a Customize+ profile. " +
        "It is the only kind of appearance that can be placed as a human actor in Actors.";
    internal const string LocalOnlyNote =
        "Saving and loading stay on this client, connected or not. Nothing is uploaded until you press Upload & Publish.";
    // Three tooltip sections explain what Save reads and when it stores a profile.
    internal const string SaveReadsHeading = "What Save reads";
    internal const string SaveReads =
        "Your character's Penumbra files and Glamourer state, and your active normal Customize+ profile, in each of two snapshots " +
        "(before and after the files are copied). Both snapshots must match, or nothing is saved.";
    internal const string SaveProfileHeading = "Customize+";
    internal const string SaveProfile =
        "If you have an active normal profile, it is stored with this saved look automatically. If Customize+ is not loaded, or it reports " +
        "no active normal profile, the look is saved without one. If the profile cannot be read, or is incompatible, malformed or has no " +
        "usable bone, nothing is saved. The result line says whether a profile was stored.";
    internal const string SaveLimitsHeading = "Limits";
    internal const string SaveLimits =
        "Nothing in Customize+ is changed. Temporary profiles, the Customize+ editor and its global default profile cannot be read. " +
        "Customize+ does not report whether it is turned off in its settings: while it is still loaded, an active profile is stored even then.";
    internal const string PendingNote = "An operation is queued or running. Wait for its result.";
    internal const string RedrawLabel = "Redraw my character";
    internal const string RedrawNote =
        "Asks Penumbra to redraw your own character once. Nothing is captured, retried or changed in Glamourer, Penumbra's settings or Customize+.";
    internal const string StoredProfileNote =
        "This saved look has a stored Customize+ profile: Upload & Publish sends that stored profile, never your current one, and the group sees its proportions.";
    internal const string NoStoredProfile = "This saved look has no stored Customize+ profile, so it uploads without one.";
    internal const string UploadNote =
        "Uploads the selected saved look to Shared looks and shares it with your private group (publishes it), with its stored Customize+ profile " +
        "if it has one. Your current Customize+ profile is never read. Publishing happens only after the upload is confirmed; " +
        "then the look is chosen in Actors. Placing stays a separate step.";
    internal const string AfterSaveNote =
        "Saves your look on this PC. When it is saved, this popup closes and the new look is listed and chosen below.";
    internal const string OpenSaveLabel = "Save a look...";
    internal const string OpenSaveNote = "Opens the Save popup: choose a label, then press Save as human look.";
    internal const string SavePopup = "Save a look##human-save";
    internal const string SavingNote = "Saving... The result appears here. Close waits for it.";
    internal const string Bc7Label = "Convert textures to BC7 (lossy, smaller)";
    internal const string Bc7Note =
        "For this save only. Uncompressed 32-bit textures (gear, body, hair and others, in any mod folder) are converted to BC7 by " +
        "Penumbra, into RSC's own folder. Penumbra's mod files are never changed: save again without this option to keep the original " +
        "look. BC7 is lossy, so the converted look can differ visibly, and an upload shares the converted files. Textures that are " +
        "already compressed, index maps (_id), and unsupported formats or sizes are kept as they are; the save's log line counts them " +
        "by reason. If a conversion cannot run or fails, the save is refused.";
    internal const string Bc7CancelNote =
        "Stops before the next texture and refuses the save. A conversion Penumbra is already running is not interrupted, and its result is not used.";
    internal const string RenameNote =
        "Changes this saved look's name on this PC only. Its published copy in Shared looks and any placed actor are not changed.";
    internal const string DeleteNote =
        "Deletes this saved look from this PC only, after you confirm. Files another saved look uses are kept. " +
        "Its published copy in Shared looks and any placed actor are not changed.";
    internal const string DeleteDisclosure =
        "Removes this saved look from this PC. Its published copy, if any, and any placed actor are not changed. Files another saved look uses are kept.";

    /// <summary>
    /// Draws the three steps. The runner publishes its status only when asked,
    /// so this asks every frame it is drawn, as the removed test panel did.
    /// </summary>
    internal void Draw(PluginConnection connection)
    {
        if (connection.HumanAppearanceDebug is not { } run)
            return;
        using var id = ImRaii.PushId("human-looks");
        run.Debug.RequestStatus();
        var view = run.Debug.Snapshot();
        var state = connection.Service.Status.State;
        if (view.ActionPending)
            ImGui.TextDisabled(PendingNote);
        DrawProblems(view);

        ImGui.Spacing();
        DrawSave(run, view);
        ImGui.Spacing();
        DrawUpload(connection, run, view, state);

    }

    // Useful errors kept from the removed panel: a latched stop, and the last refusal or failure the runner logged.
    private static void DrawProblems(AppearanceDebugSnapshot view)
    {
        if (view.SharedStop is { } stop)
        {
            ImGui.PushTextWrapPos(0f);
            ImGui.TextColored(Bad, "Human actors are stopped on this client: " + stop);
            ImGui.PopTextWrapPos();
        }
        if (view.LastProblem is { } problem)
        {
            ImGui.PushTextWrapPos(0f);
            ImGui.TextColored(Waiting, "Last issue: " + UiText.LookMessage(problem));
            ImGui.PopTextWrapPos();
        }
    }

    private void DrawSave(HumanCatalogueRun run, AppearanceDebugSnapshot view)
    {
        // Only the outcome of the save this popup started is acted on; any other save's result is ignored here.
        // It closes and chooses the look only when the shown list holds it; a saved look whose reload
        // failed keeps its identity (chosen once a later list holds it), and the popup stays open and says so.
        var step = AppearanceDebugState.Step(saveTicket, view);
        if (step != AppearanceSaveStep.Waiting && view.LastSave is { } outcome)
        {
            saveTicket = 0;
            lastSave = outcome.Text;
            lastSaveBc7 = outcome.Bc7;
            switch (step)
            {
                case AppearanceSaveStep.Revealed:
                    revealId = null;
                    Reveal(outcome.ShortId, view);
                    closeSavePopup = true;
                    break;
                case AppearanceSaveStep.SavedNotListed:
                    revealId = outcome.ShortId;
                    saveNotice = outcome.Listed
                        ? outcome.Text + " It is not in the reloaded list yet: press Load saved looks."
                        : outcome.Text;
                    break;
                default:
                    saveRefusal = outcome.Text;
                    break;
            }
        }
        else if (revealId is { } kept && view.Entries.Any(entry => entry.ShortId == kept))
        {
            // A later list (Load saved looks) holds the saved look: choose it now.
            revealId = null;
            Reveal(kept, view);
        }
        using (ImRaii.Disabled(view.ActionPending || saveTicket != 0))
        {
            if (ImGui.Button(OpenSaveLabel))
            {
                saveRefusal = null;
                saveNotice = null;
                saveBc7 = false;
                ImGui.OpenPopup(SavePopup);
            }
        }
        ItemTooltip(saveTicket != 0 ? SavingNote : view.ActionPending ? PendingNote : OpenSaveNote);
        Info(Intro + " " + LocalOnlyNote);
        // One explicit redraw request per press; the runner checks again and never captures after it.
        PanelWidgets.NextButton(RedrawLabel);
        using (ImRaii.Disabled(view.ActionPending || view.SharedBusy))
        {
            if (ImGui.Button(RedrawLabel))
                run.RequestStep(HumanCatalogueManageCommand.Redraw);
        }
        ItemTooltip(view.ActionPending ? PendingNote
            : view.SharedBusy ? "Redraw my character waits until no human actor is shown or prepared on this client." : RedrawNote);
        if (lastSave is { } saved)
        {
            ImGui.PushTextWrapPos(0f);
            ImGui.TextUnformatted("Last save: " + saved);
            ImGui.PopTextWrapPos();
            // A BC7 save's counts in one short line; the groups (why textures were kept) on its marker. Not logged in Release.
            if (lastSaveBc7 is { } bc7)
            {
                ImGui.TextDisabled(bc7.Compact);
                Info(bc7.Summary);
            }
        }

        // A modal popup with no close button of its own; Close is disabled while its save runs.
        // The width stays fixed, so text wraps inside it, and the height (0) is fitted to the
        // contents at every frame, so a wrapped refusal, the notes and the buttons always fit with no scrolling or resizing.
        ImGui.SetNextWindowSize(new Vector2(ImGui.GetFontSize() * 30f, 0f), ImGuiCond.Always);
        // No resize grip, since the size is set every frame and a drag would be undone.
        using (var popup = ImRaii.PopupModal(SavePopup, ImGuiWindowFlags.NoResize))
        {
            if (popup.Success)
            {
                if (closeSavePopup)
                {
                    ImGui.CloseCurrentPopup();
                }
                else
                {
                    ImGui.SetNextItemWidth(UiText.Scaled(240));
                    using (ImRaii.Disabled(saveTicket != 0))
                        ImGui.InputText("Look label", ref lookLabel, 64);
                    // No Customize+ choice; the step reads the current profile and stores it when there is one.
                    // The marker follows the label box, not a wrapped refusal, so it is never pushed past the fixed width.
                    Info((SaveReadsHeading, SaveReads), (SaveProfileHeading, SaveProfile), (SaveLimitsHeading, SaveLimits));
                    // Off by default, for this save only; the lossy warning is on the info marker.
                    using (ImRaii.Disabled(saveTicket != 0))
                        ImGui.Checkbox(Bc7Label + "##save-bc7", ref saveBc7);
                    Info(Bc7Note);
                    // U-T1-1: why the last save was not written, directly below the label box, in short form.
                    if (saveRefusal is { } refusal)
                    {
                        ImGui.PushTextWrapPos(0f);
                        ImGui.TextColored(Bad, AppearanceSaveOutcome.PopupText(refusal));
                        ImGui.PopTextWrapPos();
                    }
                    var validLook = HumanCatalogueLabel.Normalize(lookLabel, out var lookRefusal) is not null;
                    // Saving reads the player. Redraw still requires the whole host to be idle.
                    var saveBlock = saveTicket != 0 ? SavingNote
                        : view.PlayerCaptureBlock ?? (validLook ? null : lookRefusal ?? "Choose a valid label.");
                    using (ImRaii.Disabled(view.ActionPending || saveBlock is not null))
                    {
                        if (ImGui.Button("Save as human look"))
                        {
                            saveRefusal = null;
                            saveNotice = null;
                            revealId = null;
                            saveTicket = run.Debug.NextSaveTicket();
                            run.RequestStep(HumanCatalogueCaptureCommand.Capture + lookLabel + (saveBc7 ? HumanCatalogueCaptureCommand.Bc7 : string.Empty) +
                                HumanCatalogueCaptureCommand.CurrentProfile, saveTicket);
                        }
                    }
                    // The hover names why Save is disabled, or what happens after saving.
                    ItemTooltip(saveBlock ?? (view.ActionPending ? PendingNote : AfterSaveNote));
                    ImGui.SameLine();
                    using (ImRaii.Disabled(saveTicket != 0))
                    {
                        if (ImGui.Button("Close##save"))
                            ImGui.CloseCurrentPopup();
                    }
                    ItemTooltip(saveTicket != 0 ? SavingNote : "Closes this popup without saving.");
                    // BC7: Cancel, only while a BC7 save can still stop before its next texture.
                    if (saveTicket != 0 && run.CanCancelBc7)
                    {
                        ImGui.SameLine();
                        if (ImGui.Button("Cancel##save-bc7"))
                            run.CancelBc7();
                        ItemTooltip(Bc7CancelNote);
                    }
                    ImGui.PushTextWrapPos(0f);
                    if (saveTicket != 0)
                        ImGui.TextColored(Waiting, SavingNote);
                    // BC7: the current texture and the completed and total counts; no percentage and no estimate.
                    if (saveTicket != 0 && run.Bc7Progress is { } progress)
                        ImGui.TextColored(Waiting, $"Converting textures: {progress.Completed} of {progress.Total} done (now {progress.CurrentFile}).");
                    if (saveNotice is { } notice)
                        ImGui.TextColored(Waiting, notice);
                    ImGui.PopTextWrapPos();
                }
            }
        }
        closeSavePopup = false;
    }

    /// <summary>Chooses the look just saved by its short id, and clears the search if it would hide it.</summary>
    private void Reveal(string? shortId, AppearanceDebugSnapshot view)
    {
        selectedId = shortId ?? string.Empty;
        renameText = null;
        deletion.Disarm();
        if (view.Entries.FirstOrDefault(entry => entry.ShortId.Length > 0 && entry.ShortId == selectedId) is { } saved &&
            !AppearanceListFilter.Matches(saved.Label, savedSearch.Query))
            savedSearch.Clear();
    }

    private void DrawUpload(PluginConnection connection, HumanCatalogueRun run, AppearanceDebugSnapshot view,
        ServerConnectionState state)
    {
        ImGui.Separator();
        // The local store may be listed while connected too.
        using (ImRaii.Disabled(view.ActionPending))
        {
            if (ImGui.Button("Load saved looks")) run.RequestStep("list");
        }
        // After Scan/Refresh or a data root change the list
        // is read again as soon as no other step is queued or running. Mark the refresh as
        // done only once a list step has actually read the looks; refused (GPose, a loading screen, another step), it is
        // asked again silently, at most once a second, with nothing logged or shown.
        var listGeneration = connection.Storage.ListGeneration;
        // A data root change drops the chosen look and any rename or armed delete, so nothing
        // chosen at the old root is acted on at the new one.
        if (listGeneration != boundGeneration)
        {
            boundGeneration = listGeneration;
            if (listGeneration != 0)
            {
                selectedId = string.Empty;
                renameText = null;
                deletion.Disarm();
            }
        }
        if (listGeneration != listSeen && !run.QuietListOutstanding)
        {
            if (listAsked is { } asked && run.ListsDone != asked.Done)
            {
                listSeen = asked.Generation;
                listAsked = null;
            }
            else if (Environment.TickCount64 >= nextListTry)
            {
                nextListTry = Environment.TickCount64 + 1_000;
                var done = run.ListsDone;
                listAsked = run.RequestQuietList() ? (listGeneration, done) : null;
            }
        }
        savedSearch.Draw("saved-search", "Search saved looks");
        var ready = listGeneration == listSeen;
        var shown = ready ? view.Entries.Where(entry => AppearanceListFilter.Matches(entry.Label, savedSearch.Query)).ToArray() : [];
        ImGui.TextDisabled(!ready ? UiText.ListingNewRoot
            : view.Entries.Count == 0 && view.Usage is null ? "Load saved looks to see this PC’s library."
            : UiText.ListLine("saved looks", view.Entries.Count, shown.Length, "Save a look, then Upload & Publish to use it in Actors."));
        if (shown.Length > 0)
        {
            var height = UiText.Scaled(22);
            using var list = ImRaii.Child("##saved-looks", new Vector2(-1, ActorWindow.ListHeight(shown.Length)), true);
            if (list.Success)
            {
                if (savedSearch.Changed)
                    ImGui.SetScrollY(0);
                VirtualList.Draw(shown.Length, height, index =>
                {
                    var entry = shown[index];
                    using var row = ImRaii.PushId(entry.ShortId.Length > 0 ? entry.ShortId : entry.Label);
                    if (PanelWidgets.Row(selectedId.Length > 0 && entry.ShortId == selectedId, entry.Label,
                            $"{entry.Files} files", entry.HasProfile ? "Customize+" : "No Customize+", height,
                            $"{entry.Label} · {entry.ShortId} · {entry.Files} files · " +
                            (entry.HasProfile ? "Stored Customize+ profile" : "No stored Customize+ profile")))
                    {
                        selectedId = entry.ShortId;
                        revealId = null;
                        Disarm();
                    }
                });
            }
        }
        var chosen = VisibleChoice(shown, selectedId);
        // An armed delete or an open rename belongs to the look chosen when it started.
        deletion.Observe(chosen?.ShortId);
        if (chosen is null)
            renameText = null;
        if (chosen is null)
        {
            if (selectedId.Length > 0 && savedSearch.Active && view.Entries.Any(e => e.ShortId == selectedId))
                ImGui.TextDisabled("Selected look hidden. Clear the search to see its actions.");
            return;
        }
        ImGui.PushTextWrapPos(0f);
        ImGui.TextUnformatted($"{chosen.Label} · {chosen.ShortId}");
        ImGui.TextDisabled(chosen.HasProfile ? StoredProfileNote : NoStoredProfile);
        ImGui.PopTextWrapPos();
        var uploadBlock = HumanUploadGate.Refusal(state, connection.Service.SelfUserId) is { } refusal ? "Upload & Publish: " + refusal + "."
            : !view.SharedAvailable ? "Upload & Publish: the human host is unavailable on this client."
            : null;
        using (ImRaii.Disabled(view.ActionPending || uploadBlock is not null))
        {
            // One action per press: the button stays disabled while any step is queued or running.
            // The stored profile goes with the look exactly when it has one; the step re-checks the entry.
            if (ImGui.Button("Upload & Publish"))
                run.RequestStep("upload-publish " + chosen.Label + (chosen.HasProfile ? HumanCatalogueCaptureCommand.WithProfile : string.Empty));
        }
        // The hover names why Upload & Publish is disabled (connection, SyncReady, sign-in, host, choice), or what it does.
        ItemTooltip(view.ActionPending ? PendingNote : uploadBlock ?? UploadNote);
        // The action stays short; its long guidance is on the marker beside it.
        Info(UploadNote);
        ImGui.TextWrapped("Shares this saved look with your private group.");
        if (uploadBlock is not null)
            ImGui.TextWrapped(uploadBlock);
        if (ImGui.CollapsingHeader("Manage local copy"))
            DrawManage(run, view, chosen);
        else
            Disarm();
    }

    internal static AppearanceDebugEntry? VisibleChoice(IReadOnlyList<AppearanceDebugEntry> shown, string id)
    {
        if (id.Length == 0)
            return null;
        AppearanceDebugEntry? result = null;
        foreach (var row in shown)
        {
            if (row.ShortId != id)
                continue;
            if (result is not null)
                return null;
            result = row;
        }
        return result;
    }

    internal void Disarm()
    {
        deletion.Disarm();
        renameText = null;
    }

    private void DrawManage(HumanCatalogueRun run, AppearanceDebugSnapshot view, AppearanceDebugEntry chosen)
    {
        using var id = ImRaii.PushId("manage");
        using var disabled = ImRaii.Disabled(view.ActionPending);
        if (renameText is null)
        {
            if (ImGui.Button("Rename"))
            {
                renameText = chosen.Label;
                deletion.Disarm();
            }
            ItemTooltip(view.ActionPending ? PendingNote : RenameNote);
        }
        else
        {
            ImGui.SetNextItemWidth(UiText.Scaled(240));
            string text = renameText ?? chosen.Label;
            var entered = ImGui.InputText("New name", ref text, 64, ImGuiInputTextFlags.EnterReturnsTrue);
            renameText = text;
            var cancel = ImGui.IsItemFocused() && ImGui.IsKeyPressed(ImGuiKey.Escape);
            var refusal = HumanCatalogueLabel.Normalize(text, out var why) is null ? why ?? "Choose a valid name." : null;
            ImGui.SameLine();
            using (ImRaii.Disabled(refusal is not null))
            {
                if ((ImGui.Button("Save name") || entered) && refusal is null)
                {
                    run.RequestStep(HumanCatalogueManageCommand.Rename + chosen.Label + HumanCatalogueManageCommand.RenameSeparator + text.Trim());
                    renameText = null;
                    return;
                }
            }
            ImGui.SameLine();
            if (ImGui.Button("Cancel##rename") || cancel)
            {
                renameText = null;
                return;
            }
            if (refusal is not null)
                ImGui.TextColored(Waiting, refusal);
        }
        if (renameText is null)
            ImGui.SameLine();
        if (!deletion.ArmedFor(chosen.ShortId))
        {
            using (ImRaii.Disabled(chosen.ShortId.Length == 0))
            {
                if (ImGui.Button("Delete local copy"))
                {
                    deletion.Arm(chosen.ShortId);
                    renameText = null;
                }
            }
            ItemTooltip(view.ActionPending ? PendingNote : chosen.ShortId.Length == 0 ? "Press Load saved looks again to delete this saved look." : DeleteNote);
        }
        else
        {
            if (ImGui.Button("Confirm delete"))
            {
                run.RequestStep(HumanCatalogueManageCommand.Delete + chosen.ShortId + " " + chosen.Label);
                deletion.Disarm();
                return;
            }
            ImGui.SameLine();
            if (ImGui.Button("Cancel##delete"))
                deletion.Disarm();
            ImGui.PushTextWrapPos(0f);
            ImGui.TextColored(Waiting, $"Delete \"{chosen.Label}\"? " + DeleteDisclosure);
            ImGui.PopTextWrapPos();
        }
    }

    /// <summary>The width every tooltip here wraps at, in font sizes.</summary>
    private const float TooltipWidthInFonts = 28f;

    /// <summary>A small info marker on the same line, with a word-wrapped tooltip.</summary>
    internal static void Info(string text)
    {
        ImGui.SameLine();
        InfoMarker();
        if (ImGui.IsItemHovered())
            Tooltip(text);
    }

    /// <summary>A small info marker on the same line, with a tooltip of headed, word-wrapped sections.</summary>
    private static void Info(params (string Heading, string Body)[] sections)
    {
        ImGui.SameLine();
        InfoMarker();
        if (!ImGui.IsItemHovered())
            return;
        ImGui.BeginTooltip();
        ImGui.PushTextWrapPos(ImGui.GetFontSize() * TooltipWidthInFonts);
        for (var index = 0; index < sections.Length; index++)
        {
            if (index > 0)
                ImGui.Spacing();
            ImGui.TextUnformatted(sections[index].Heading);
            ImGui.TextDisabled(sections[index].Body);
        }
        ImGui.PopTextWrapPos();
        ImGui.EndTooltip();
    }

    private static void InfoMarker()
    {
        using (ImRaii.PushFont(UiBuilder.IconFont))
            ImGui.TextDisabled(FontAwesomeIcon.InfoCircle.ToIconString());
    }

    /// <summary>The last item's word-wrapped tooltip, shown while it is disabled too.</summary>
    internal static void ItemTooltip(string text)
    {
        if (ImGui.IsItemHovered(ImGuiHoveredFlags.AllowWhenDisabled))
            Tooltip(text);
    }

    private static void Tooltip(string text)
    {
        ImGui.BeginTooltip();
        ImGui.PushTextWrapPos(ImGui.GetFontSize() * TooltipWidthInFonts);
        ImGui.TextUnformatted(text);
        ImGui.PopTextWrapPos();
        ImGui.EndTooltip();
    }
}
