using System.Numerics;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface.Utility.Raii;
using RSyncStageCraft.Adapters;
using RSyncStageCraft.Core.Actors;
using RSyncStageCraft.Core.Actors.Humans;
using RSyncStageCraft.Core.Connection;
using RSyncStageCraft.Core.Furniture;
using RSyncStageCraft.Core.Protocol;

namespace RSyncStageCraft.Ui;

/// <summary>
/// Routes placement and edits through the shared human host. Local capacity checks avoid unnecessary
/// requests. The server enforces ownership and the event stream drives rendering.
/// <para>Only the owner can change a spawned human. Send one weapon visibility update against the displayed
/// revision. Each client redraws the actor at the same position and facing.</para>
/// </summary>
internal sealed class HumanActorsSection
{
    private static float Row => UiText.Scaled(22f);
    private static readonly Vector4 Waiting = new(0.95f, 0.8f, 0.35f, 1f);
    private static readonly Vector4 Bad = new(0.95f, 0.45f, 0.4f, 1f);

    private readonly PluginConnection connection;
    private readonly Func<PlayerPose?> pose;
    private readonly SelectionCoordinator selection;
    private readonly HumanActorDraft draft = new();
    private readonly ActorDeleteConfirmation deletion = new();
    private readonly EditCommitSession edits = new();
    private volatile ActionFeedback? message;
    private volatile SceneCommandIssue? commandIssue;
    private string? draftMessage;
    private int pending;
    private int loading;
    private readonly SceneSearch lookSearch = new();

    internal void ResetPicker() { if(connection.HumanAppearanceDebug is { } library) library.SpawnName=""; lookSearch.Clear(); picked=null; pickerError=null; confirm=null; recovery=null; missingReview=0; }

    internal HumanActorsSection(PluginConnection connection, Func<PlayerPose?> pose, SelectionCoordinator selection)
    {
        this.connection = connection;
        this.pose = pose;
        this.selection = selection;
    }

    /// <summary>The desired humans in the player's current scene (the host's scene rule).</summary>
    internal IReadOnlyList<HumanActorState> Here(SceneLocation? here) =>
        HumanActorsHere.In(connection.Runtime.HumanActors.Read(), here);

    /// <summary>Whether the HV-6 run and the human gizmo are composed (otherwise no human row or control is offered).</summary>
    internal bool Available => connection.HumanShared is not null && connection.HumanGizmo is not null;

    /// <summary>Once per frame, before any other part: the gizmo's pump, as the old section's Draw did first.</summary>
    internal void Begin() => connection.HumanGizmo?.Pump();

    /// <summary>This section's own sending line and last result.</summary>
    internal void DrawStatus(bool showingPicker)
    {
        if (Volatile.Read(ref pending) > 0)
            ImGui.TextDisabled("Sending...");
        if (!showingPicker && connection.HumanLooks.LoadError(connection.Service.SelfUserId) is { } error)
            ImGui.TextWrapped(error);
        if (message is { } feedback && feedback.Visible(Environment.TickCount64))
            ImGui.TextWrapped(feedback.Text);
    }

    /// <summary>The Human actors part: look choice, Load my human looks and Place human here (unchanged checks).</summary>
    internal void DrawPlace(bool connected, SceneLocation? here, int creaturesHere)
    {
        if (connection.HumanShared is not { } run || connection.HumanGizmo is not { } gizmo)
        {
            ImGui.TextColored(Bad, HumanHostStatus.HostUnavailable);
            return;
        }
        DrawPlace(run, gizmo.View, connected, here, Here(here).Count, creaturesHere);
    }

    private void DrawPlace(HumanSharedActorRun run, HumanGizmoView gizmo, bool connected, SceneLocation? here, int humansHere, int creaturesHere)
    {
        if (connection.HumanAppearanceDebug is not { } library) return;
        var target=pose()?.NewPlacement(here);
        var blocked=run.PlaceBlock
            ?? PlaceBlock.Reason(connected,target!=null,null,gizmo.CanEdit && connection.Gizmo.View.CanEdit)
            ?? HumanCoexistence.HumanPlaceRefusal(humansHere,creaturesHere);
        DrawSource(library,here,null,blocked!=null || pending>0,target?.Position ?? default,target?.Rotation ?? 0);
        if (blocked!=null) ImGui.TextColored(Waiting,blocked);
    }

    private LibraryLook? picked;
    private (RscObjectId Id,ObjectRevision Revision,LibraryLook? Saved,long Serial)? confirm;
    private (RscObjectId Id,ObjectRevision Revision,long Serial)? recovery;
    private long missingReview;
    private string? pickerError;

    private void DrawSource(HumanCatalogueRun library,SceneLocation? here,HumanActorState? actor,bool locked,
        Vector3 position=default,float yaw=0)
    {
        var view=library.LibraryStatus;
        if (picked!=null && !view.Looks.Contains(picked))
        {
            picked=null;
            confirm=null;
            pickerError="Library changed. Choose an appearance again.";
        }
        using (ImRaii.Disabled(view.Working))
        {
            if (ImGui.BeginCombo("Appearance",picked==null ? "My appearance" : Label(picked)))
            {
                if (ImGui.Selectable("My appearance",picked==null)) { picked=null; confirm=null; pickerError=null; }
                if (view.Looks.Length>0)
                    lookSearch.Draw("saved","Search saved appearances");
                foreach (var look in view.Looks.Where(x=>lookSearch.Matches(Label(x)))
                    .OrderByDescending(x=>x.Favorite).ThenBy(Label,StringComparer.OrdinalIgnoreCase))
                    if (ImGui.Selectable(Label(look)+"###"+look.Id.ToString("N"),picked==look))
                    { picked=look; confirm=null; pickerError=null; }
                ImGui.EndCombo();
            }
            if (!library.Sharing && ImGui.SmallButton("Refresh saved appearances"))
                pickerError=library.StartLibrary(HumanCatalogueRun.LibraryAction.Read);
            if (pickerError!=null) ImGui.TextWrapped(pickerError);
            ImGui.TextWrapped("Shares this appearance with players on this server.");
            var queueing=library.Sharing;
            var queueBlocked=queueing && (!library.CanQueue || picked==null || library.WaitingLabels.Length>=5);
            if(queueBlocked) ImGui.TextDisabled(!library.CanQueue ? "Wait for the server check before queuing." : picked==null ? "Wait for capture or choose a saved appearance to queue." : "Queue full.");
            using (ImRaii.Disabled(locked || queueBlocked || here==null || pickerError!=null))
            {
                if (actor==null)
                {
                    ImGui.InputTextWithHint("##humanName","Shared name (optional)",ref library.SpawnName,256);
                    if (ImGui.Button(queueing ? "Queue saved spawn" : picked==null ? "Spawn from my appearance" : "Spawn from saved appearance") &&
                        here is { } location)
                        library.StartActor(connection,HumanCatalogueRun.ActorAction.Spawn,location,picked,null,position,yaw);
                }
                else
                {
                    var key=(actor.ObjectId,actor.Revision,picked,connection.Service.SessionSerial);
                    if (confirm!=key)
                    {
                        if (ImGui.Button(queueing ? "Queue saved appearance" : picked==null ? "Sync my appearance" : "Apply saved appearance"))
                        {
                            if(connection.Configuration.ConfirmLookReplacement) confirm=key;
                            else if(here is { } targetPlace)
                                library.StartActor(connection,HumanCatalogueRun.ActorAction.Replace,targetPlace,picked,actor);
                        }
                    }
                    else
                    {
                        ImGui.TextWrapped($"Replace the appearance of {actor.CustomName ?? SceneHere.HumanLabel(actor)} for everyone? Its name and position stay the same.");
                        if (ImGui.Button("Replace appearance") && here is { } location)
                        {
                            confirm=null;
                            library.StartActor(connection,HumanCatalogueRun.ActorAction.Replace,location,picked,actor);
                        }
                        ImGui.SameLine();
                        if (ImGui.Button("Cancel##replacement")) confirm=null;
                    }
                }
            }
        }
        if (!library.Sharing && library.ActorNotice is { } line)
        {
            ImGui.TextWrapped(line);
            if(library.Savings is { } savings) HumanLookControls.Info(savings);
        }
        if (here is { } place && !library.Sharing && library.WaitingLabels.Length==0 && ImGui.TreeNode("Replacement recovery"))
        {
            if (ImGui.Button("Check last change"))
                library.StartActor(connection,HumanCatalogueRun.ActorAction.Check,place);
            if (ImGui.Button("Close pending change"))
                library.StartActor(connection,HumanCatalogueRun.ActorAction.Close,place);
            if (actor==null && connection.Service.SessionSerial is >0)
            {
                var serial=connection.Service.SessionSerial;
                if (missingReview!=serial)
                {
                    if (ImGui.Button("Review missing actor...")) missingReview=serial;
                }
                else
                {
                    ImGui.TextWrapped("Only for a missing actor after recovery. Keep the earlier receipt and accept the server’s current account history. The old result remains unknown. No actor will be created.");
                    if (ImGui.Button("Accept missing actor"))
                    {
                        missingReview=0;
                        library.StartActor(connection,HumanCatalogueRun.ActorAction.AcceptMissing,place);
                    }
                    ImGui.SameLine();
                    if (ImGui.Button("Cancel##missing")) missingReview=0;
                }
            }
            if (actor!=null)
            {
                var key=(actor.ObjectId,actor.Revision,connection.Service.SessionSerial);
                if (recovery!=key)
                {
                    if (ImGui.Button("Review server copy...")) recovery=key;
                }
                else
                {
                    ImGui.TextWrapped("Verify this actor first. Accept the current server copy after a restore or missing local history? No edit will be sent.");
                    if (ImGui.Button("Accept current appearance"))
                    {
                        recovery=null;
                        library.StartActor(connection,HumanCatalogueRun.ActorAction.AcceptCurrent,place,actor:actor);
                    }
                    ImGui.SameLine();
                    if (ImGui.Button("Cancel##recover")) recovery=null;
                }
            }
            ImGui.TreePop();
        }
        else if (actor!=null) recovery=null;
        else missingReview=0;

        static string Label(LibraryLook item) => (item.Folder.Length>0 ? item.Folder+"/" : "")+item.Name+" (saved)";
    }

    /// <summary>
    /// The human gizmo's selection-change path for Confirm delete
    /// (see <see cref="ActorWindow.ObserveSelection"/>). An armed
    /// human that is no longer among this scene's humans (the same snapshot
    /// the rows read) also disarms it. OC: so does a session or account change.
    /// </summary>
    internal void ObserveSelection(SceneLocation? scene)
    {
        var selected = connection.HumanGizmo?.View.Selected;
        deletion.ObserveSelection(selected, scene,
            deletion.Armed is null || (selected is { } id && Here(scene).Any(human => human.ObjectId == id)),
            connection.Service.SessionSerial);
        // Before any commit, even while the editor is hidden (the same rule as the other editors).
        // Every frame, so an edit whose editor was not drawn (closed, locked or no longer selected) is discarded too.
        if (edits.Observe(EditControls.ContextOf(connection,
                selected is { } shown ? Here(scene).FirstOrDefault(human => human.ObjectId == shown) : null, scene)))
            draft.Reset();
    }

    internal bool ActionPending => Volatile.Read(ref pending) > 0 || edits.IsOpen;

    internal void RunHumanActorAction(HumanActorState human, RowAction action, PlayerPose? player)
    {
        if (connection.HumanShared is not { } run || connection.HumanGizmo is not { } gizmo)
            return;
        DiscardEdits();
        deletion.Disarm();
        if (action == RowAction.Delete)
        {
            Send(run.DeleteHumanAsync(human), "Deleted the human actor. Its look stays in your catalogue.", human.ObjectId);
            return;
        }
        if (!EditControls.TryTransform(connection.History, human, action, player?.Position, (target, origin) =>
            gizmo.Apply(human, target.Position, target.Yaw, origin)))
            draftMessage = "No change applied. Check the current position and edit history.";
    }

    /// <summary>Drop unfinished fields without sending an edit.</summary>
    internal void DiscardEdits()
    {
        edits.Close();
        draft.Reset();
    }

    /// <summary>The selected human among these rows, if any (the human gizmo's selection).</summary>
    internal HumanActorState? Selected(IReadOnlyList<HumanActorState> humans) =>
        connection.HumanGizmo is { } gizmo ? humans.FirstOrDefault(human => human.ObjectId == gizmo.View.Selected) : null;

    /// <summary>
    /// One human row of the Actors tab's Actors here list (UI 2: the host's own status
    /// as its dot). OC: a click selects through the coordinator; the detail is
    /// the host's compact stage text, or the distance once the human is visible.
    /// </summary>
    internal void DrawRow(HumanActorState human, PlayerPose? player, ObjectRowMenu menu)
    {
        if (connection.HumanShared is not { } run || connection.HumanGizmo is null)
            return;
        var self = connection.Service.SelfUserId;
        var status = run.HostStatus.Find(human.ObjectId);
        using var id = ImRaii.PushId(human.ObjectId.Value.ToString("N"));
        var isSelected = selection.Selected == human.ObjectId;
        var dot = ActorStatusDots.ForHuman(status);
        ActorStatusDots.Draw(dot, Row);
        var name = SceneHere.HumanLabel(human);
        var distance = player is null ? $"facing {HumanActorDraft.FacingOf(human):0} deg" : $"{Vector3.Distance(player.Position, PositionOf(human)):0.0} y away";
        var owner = HumanActorsHere.IsEditableBy(human, self) ? "Yours" : "Read only";
        if (menu.Row(human, isSelected, name, HumanHostStatus.Short(status) ?? "Human", owner, Row,
                $"{name} · Human · {distance} · {Owner(human, self)}\n{dot.Reason}"))
            selection.Select(isSelected ? null : human.ObjectId);
    }

    /// <summary>
    /// The selected human's part, when a human is selected: read-only for
    /// another owner, otherwise its properties. False when no human is selected.
    /// </summary>
    internal bool DrawSelected(bool connected, IReadOnlyList<HumanActorState> humans, PlayerPose? player, SceneLocation place)
    {
        if (connection.HumanShared is not { } run || connection.HumanGizmo is not { } gizmo)
        {
            deletion.Disarm();
            return false;
        }
        var view = gizmo.View;
        var selected = humans.FirstOrDefault(human => human.ObjectId == view.Selected);
        // A pending Confirm delete is only for the selected human in this scene.
        deletion.Sync(selected?.ObjectId, place);
        if (selected is null)
            return false;
        var self = connection.Service.SelfUserId;
        var status = run.HostStatus.Find(selected.ObjectId);
        if(connected && status is { Refused:true, Reason:{ } problem } &&
            HumanSharedActorRun.CanRetryDownload(problem) &&
            ImGui.SmallButton("Retry appearance download")) run.RequestLocalRetry(selected);
        if (!HumanActorsHere.IsEditableBy(selected, self))
        {
            ImGui.TextDisabled($"Owned by {HumanActorsHere.OwnerLabel(selected)}: read-only (only its owner can change it).");
            ImGui.TextDisabled(HumanWeaponDisplay.Describe(selected.WeaponVisibility, run.SavedWeaponOf(selected.AppearanceBundleId)));
            return true;
        }
        DrawProperties(run, gizmo, view, connected, selected, player, status, place);
        return true;
    }

    private void DrawProperties(HumanSharedActorRun run, HumanGizmoController gizmo, HumanGizmoView view, bool connected,
        HumanActorState human, PlayerPose? player, HumanHostObjectStatus? status, SceneLocation place)
    {
        using var id = ImRaii.PushId("human-" + human.ObjectId.Value.ToString("N"));
        var locked = !connected || !view.CanEdit || Volatile.Read(ref pending) > 0 || connection.Service.Scenes.IsTargetBusy(human.ObjectId);
        if (draft.ObjectId != human.ObjectId)
            draftMessage = null;
        draft.Sync(human, locked);
        // Why the row's actions are disabled, from the same values that lock them.
        var lockedWhy = UiText.ActorBlock(connected, view.CanEdit, Volatile.Read(ref pending) > 0);
        using (ImRaii.Disabled(locked))
        {
            if (player is not null)
            {
                // Position only: the facing is kept.
                if (ImGui.Button("Move to me"))
                    RunHumanActorAction(human, RowAction.Move, player);
                HumanLookControls.ItemTooltip(lockedWhy ?? "Moves this human to where you stand; its facing is kept.");
                ImGui.SameLine();
            }
            if (deletion.Draw(human.ObjectId, place))
                RunHumanActorAction(human, RowAction.Delete, player);
        }
        if (EditControls.DrawHistory(connection, human, locked) is { } action)
            RunHumanActorAction(human, action, player);
        EditControls.DrawNotice(connection, human.ObjectId);
        if (commandIssue is { } issue && issue.Target == human.ObjectId)
            ImGui.TextWrapped(issue.Text);
        if (draftMessage is { } typed)
            ImGui.TextColored(Waiting, typed);

        var position = draft.Position;
        float x = position.X, y = position.Y, z = position.Z, facing = draft.Facing;
        EditControls.BeginFields();
        ScrubControls.PositionHeader(connection.ShowGizmo, locked);
        using (ImRaii.Disabled(locked))
            ScrubControls.Position(connection.ShowGizmo.Locks, connection.Configuration.Building.Distance, "human-position", ref x, ref y, ref z, ImGui.GetContentRegionAvail().X);
        GizmoModes.Toggle(connection.ShowGizmo, canRotate: true);
        if (view.Phase != HumanGizmoPhase.Idle || (connection.ShowGizmo.Shown && status?.Kind != HumanHostStatusKind.Visible))
            ImGui.TextDisabled(view.Phase switch
            {
                HumanGizmoPhase.Dragging => "Dragging the gizmo; the human moves when you let go and the server answers.",
                HumanGizmoPhase.Saving => "Saving (waiting for the server)...",
                _ => status?.Kind == HumanHostStatusKind.Visible ? "Drag the gizmo in the world." : "The gizmo is shown once the human is visible here.",
            });
        if (view.Message is { } note)
            ImGui.TextColored(Waiting, note);

        using (ImRaii.Disabled(locked))
        {
            ImGui.TextUnformatted("Facing (degrees)");
            ScrubControls.FacingBar("human", ref facing, ImGui.GetContentRegionAvail().X, connection.Configuration.Building.Degrees);
            if (!locked)
            {
                // Only the edited field's own change goes into the draft; its own completion commits it.
                var step = StepEdit(human, place, EditControls.EndFields());
                if (step.ApplyChange)
                    draft.Edit(new Vector3(x, y, z), facing);
                if (step.Decision == EditDecision.Commit)
                    CommitDraft(gizmo);
            }
        }
        ImGui.TextUnformatted("Controls");
        HumanLookControls.Info("This changes visibility only. The model depends on the local job when the actor is created. " +
            HumanWeaponDisplay.RedrawNotice);
        DrawWeapon(run, human, locked || !gizmo.View.CanEdit);
        if (connection.HumanAppearanceDebug is { } library && ImGui.TreeNode("Change appearance"))
        {
            DrawSource(library,place,human,locked || !gizmo.View.CanEdit);
            ImGui.TreePop();
        }
        else confirm=null;
    }

    /// <summary>
    /// Protocol 8, the owner's human: Show sheathed weapon (on As saved look it
    /// shows the saved look's own value, with a note) and Use saved look's
    /// setting. Each sends one display update from the shown revision; nothing
    /// is recaptured and the look is not changed.
    /// </summary>
    private void DrawWeapon(HumanSharedActorRun run, HumanActorState human, bool locked)
    {
        var saved = run.SavedWeaponOf(human.AppearanceBundleId);
        var ticked = HumanWeaponDisplay.Ticked(human.WeaponVisibility, saved);
        using (ImRaii.Disabled(locked))
        {
            var shown = ticked;
            if (ImGui.Checkbox(HumanWeaponDisplay.CheckboxLabel + "##human-weapon", ref shown) && shown != ticked)
            {
                DiscardEdits();
                var value = HumanWeaponDisplay.Toggled(ticked);
                Send(run.SendDisplayAsync(human, value),
                    value == HumanWeaponVisibility.Shown ? "The sheathed weapon is shown." : "The sheathed weapon is hidden.", human.ObjectId);
            }
            if (HumanWeaponDisplay.Note(human.WeaponVisibility, saved) is { } note)
            {
                ImGui.SameLine();
                ImGui.TextDisabled(note);
            }
            var asSaved = human.WeaponVisibility == HumanWeaponVisibility.AsSavedLook;
            using (ImRaii.Disabled(asSaved))
            {
                if (ImGui.Button(HumanWeaponDisplay.UseSavedLabel + "##human-weapon-saved"))
                {
                    DiscardEdits();
                    Send(run.SendDisplayAsync(human, HumanWeaponVisibility.AsSavedLook), "The human uses its saved look's weapon setting.", human.ObjectId);
                }
            }
            if (locked || asSaved)
                HumanLookControls.ItemTooltip(asSaved ? UiText.AlreadySavedSetting : UiText.ActorBusy);
        }
    }

    /// <summary>Cancellation first (context, then Escape), then completion, which makes the one apply call.</summary>
    private EditStep StepEdit(HumanActorState human, SceneLocation place, EditSignals signals)
    {
        if (EditControls.ContextOf(connection, human, place) is not { } context)
        {
            if (edits.IsOpen)
                DiscardEdits();
            return EditStep.Nothing;
        }
        var step = edits.Step(context, signals);
        if (step.Decision == EditDecision.Discard)
        {
            draft.Reset();
            draftMessage = null;
        }
        return step;
    }

    // A finished edit: the existing validated draft, then one update through the gizmo's commit path.
    private void CommitDraft(HumanGizmoController gizmo)
    {
        var result = draft.TryApply();
        switch (result.Status)
        {
            case FurnitureDraftApplyStatus.Ready:
                draftMessage = gizmo.Apply(result.Basis!, result.Position, result.Yaw)
                    ? null
                    : gizmo.View.Message ?? "Another change is in progress; not applied.";
                if (draftMessage is not null)
                    draft.Reset();
                break;
            case FurnitureDraftApplyStatus.NothingChanged:
                draftMessage = null;
                break;
            default:
                draft.Reset();
                draftMessage = result.Message;
                break;
        }
    }

    /// <summary>Lists the catalogue and classifies it (manifests only, with AllowHumanPackages), off the draw thread.</summary>
    internal static string? PickerPrompt(RscUserId? self, bool loading, string? error, bool loaded, int count)
    {
        if (self is not { IsValid: true })
            return HumanLookSelection.NotSignedIn;
        if (loading)
            return "Loading your published looks…";
        if (error is not null)
            return error;
        if (!loaded)
            return "Refresh to load your published looks.";
        return count == 0 ? "No published looks. Upload & Publish a saved look in Appearances." : null;
    }

    private void DrawPicker(IReadOnlyList<HumanLookRow> looks, HumanLookRow? chosen)
    {
        if (!ImGui.IsPopupOpen("##human-picker"))
            return;
        PanelWidgets.PickerSize();
        using var popup = ImRaii.Popup("##human-picker");
        if (!popup.Success)
            return;
        if (ImGui.IsWindowAppearing())
            ImGui.SetKeyboardFocusHere();
        lookSearch.Draw("published", "Search published looks");
        var shown = looks.Where(row => lookSearch.Matches(HumanLookChoice.Name(row))).ToArray();
        if (shown.Length == 0)
            ImGui.TextDisabled(SceneSearch.Empty(looks.Count, "No published looks."));
        using var list = ImRaii.Child("##look-list", new Vector2(-1, 0), true);
        if (!list.Success)
            return;
        if (lookSearch.Changed)
            ImGui.SetScrollY(0);
        VirtualList.Draw(shown.Length, Row, i =>
        {
            var row = shown[i];
            var id = row.Bundle.BundleId;
            using var scope = ImRaii.PushId(id.Value);
            if (PanelWidgets.Row(chosen?.Bundle.BundleId == id, HumanLookChoice.Name(row), "Published", id.Value[..8], Row))
            {
                connection.HumanLooks.Choose(id);
                ImGui.CloseCurrentPopup();
            }
        });
    }

    private void Load()
    {
        if (connection.Appearance is not { } authoring || Interlocked.Exchange(ref loading, 1) != 0)
            return;
        var self = connection.Service.SelfUserId;
        var session = connection.Service.SessionSerial;
        var ticket = connection.HumanLooks.BeginLoad();

        void Refuse(string detail)
        {
            if (session != connection.Service.SessionSerial || self != connection.Service.SelfUserId ||
                !connection.HumanLooks.RefuseLoad(ticket, detail))
                return;
            connection.Notices.Post(PlayerEvent.Appearance);
        }

        _ = Task.Run(async () =>
        {
            try
            {
                // Live data root: one top-level storage operation, in the session this draw read.
                using var storage = await connection.EnterAppearanceAsync(authoring, CancellationToken.None).ConfigureAwait(false);
                var (result, rows) = await HumanLookCatalogue.LoadAsync(authoring.Client, self, CancellationToken.None).ConfigureAwait(false);
                if (session != connection.Service.SessionSerial || self != connection.Service.SelfUserId)
                    return;
                if (result.Succeeded)
                {
                    // A newer load (from here or Appearances) already applied wins; this one is dropped.
                    connection.HumanLooks.CompleteLoad(ticket, self, rows);
                }
                else
                    Refuse($"Could not load human looks. {result.Message}");
            }
            catch (Exception exception) when (exception is not OutOfMemoryException)
            {
                Refuse($"The human looks could not be loaded ({exception.GetType().Name}).");
            }
            finally
            {
                Volatile.Write(ref loading, 0);
            }
        });
    }

    private string Owner(HumanActorState human, RscUserId? self) =>
        HumanActorsHere.IsEditableBy(human, self) ? "yours" : $"owned by {HumanActorsHere.OwnerLabel(human)}";

    private static Vector3 PositionOf(HumanActorState human) => new(human.Position.X, human.Position.Y, human.Position.Z);

    private void Send(Task<ServerCommandResult> command, string success, RscObjectId? target = null)
    {
        Interlocked.Increment(ref pending);
        _ = command.ContinueWith(task =>
        {
            var result = task.IsCompletedSuccessfully ? task.Result : null;
            var issue = SceneCommandIssue.For(result, target);
            commandIssue = issue;
            message = ActionFeedback.Create(issue?.Text ?? (result?.Completed == true ? success : "Cancelled."),
                result?.Completed == true, Environment.TickCount64);
            if (issue is not null)
                connection.Notices.Post(issue.Event);
            Interlocked.Decrement(ref pending);
        }, TaskScheduler.Default);
    }
}
