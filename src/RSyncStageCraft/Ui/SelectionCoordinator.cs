using RSyncStageCraft.Adapters;
using RSyncStageCraft.Core.Actors.Humans;
using RSyncStageCraft.Core.Protocol;

namespace RSyncStageCraft.Ui;

/// <summary>
/// What the selection coordinator reads and routes to.
/// The two gizmo controllers stay as they are; this only names them.
/// </summary>
internal interface ISelectionTargets
{
    /// <summary>The furniture, light and non-human gizmo's selection (<c>connection.Gizmo</c>).</summary>
    RscObjectId? ObjectSelected { get; }

    /// <summary>The human gizmo's selection (<c>connection.HumanGizmo</c>), or null without one.</summary>
    RscObjectId? HumanSelected { get; }

    /// <summary>Whether the human gizmo is composed (otherwise a human cannot be selected).</summary>
    bool HumansAvailable { get; }

    void SelectObject(RscObjectId? objectId);

    void SelectHuman(RscObjectId? objectId);

    /// <summary>Whether the id is a shared human's (routed to the human gizmo).</summary>
    bool IsHuman(RscObjectId objectId);

    /// <summary>
    /// The per-kind "here" rule: a human is here when it is among the
    /// current scene's humans (<c>HumanActorsHere.In</c>); any other object
    /// when it is a desired furnishing, light or non-human at this place.
    /// </summary>
    bool IsHere(RscObjectId objectId, bool human);
}

/// <summary>
/// Owns selection across both gizmos. Route shared humans to the human gizmo and other objects to the
/// furniture gizmo. Clear the other gizmo on each selection.
/// <para>Change the open state only when selection changes. Writing it every frame would undo Esc. Run
/// <see cref="ObserveHere"/> before drawing windows, even with the main window closed, to drop targets that
/// left the scene.</para>
/// </summary>
internal sealed class SelectionCoordinator
{
    /// <summary>The one-line notice a tab shows after the here rule dropped the selection.</summary>
    internal const string GoneNotice = "The selected object is no longer here.";

    private readonly ISelectionTargets targets;
    private Action<bool>? setOpen;
    private Action? bringToFront;

    internal SelectionCoordinator(ISelectionTargets targets)
    {
        ArgumentNullException.ThrowIfNull(targets);
        this.targets = targets;
    }

    /// <summary>The selected object, the human's first (both are never set through this coordinator).</summary>
    internal RscObjectId? Selected => targets.HumanSelected ?? targets.ObjectSelected;

    internal bool SelectedIsHuman => targets.HumanSelected is not null;

    /// <summary>Counts selection changes, so a list can scroll a target into view once and OC can reset its offset.</summary>
    internal int Changes { get; private set; }

    /// <summary><see cref="GoneNotice"/> after the here rule dropped the selection, until the next selection.</summary>
    internal string? Notice { get; private set; }

    /// <summary>Object controls' open state (written only by <see cref="Select"/> on a change) and its Bring to front.</summary>
    internal void Attach(Action<bool> objectControlsOpen, Action objectControlsToFront)
    {
        ArgumentNullException.ThrowIfNull(objectControlsOpen);
        ArgumentNullException.ThrowIfNull(objectControlsToFront);
        setOpen = objectControlsOpen;
        bringToFront = objectControlsToFront;
    }

    /// <summary>A tab's "Bring to front": Object controls in front, nothing else changes.</summary>
    internal void BringToFront() => bringToFront?.Invoke();

    /// <summary>Selects one object (routed by kind; the other gizmo is cleared), or clears the selection.</summary>
    internal void Select(RscObjectId? objectId)
    {
        var before = Selected;
        if (objectId is { } chosen && targets.IsHuman(chosen))
        {
            targets.SelectObject(null);
            // Without the human gizmo no human can be selected (as before: no human row was offered).
            targets.SelectHuman(targets.HumansAvailable ? chosen : null);
        }
        else
        {
            targets.SelectHuman(null);
            targets.SelectObject(objectId);
        }
        var after = Selected;
        if (after is not null)
            Notice = null;
        if (after == before)
            return;
        Changes++;
        setOpen?.Invoke(after is not null);
    }

    /// <summary>
    /// Every frame, before the observers: a selection that is not here (by
    /// its kind's rule) is dropped, which closes Object controls. True when
    /// it dropped one.
    /// </summary>
    internal bool ObserveHere()
    {
        if (Selected is not { } chosen || targets.IsHere(chosen, SelectedIsHuman))
            return false;
        Select(null);
        Notice = GoneNotice;
        return true;
    }
}

/// <summary>The coordinator's targets in the plugin, from the connection's own gizmos and desired state.</summary>
internal sealed class ConnectionSelectionTargets : ISelectionTargets
{
    private readonly PluginConnection connection;
    private readonly Func<ClientPlace?> location;

    internal ConnectionSelectionTargets(PluginConnection connection, Func<ClientPlace?> location)
    {
        this.connection = connection;
        this.location = location;
    }

    public RscObjectId? ObjectSelected => connection.Gizmo.View.Selected;

    public RscObjectId? HumanSelected => connection.HumanGizmo?.View.Selected;

    public bool HumansAvailable => connection.HumanGizmo is not null;

    public void SelectObject(RscObjectId? objectId) => connection.Gizmo.Select(objectId);

    public void SelectHuman(RscObjectId? objectId) => connection.HumanGizmo?.Select(objectId);

    public bool IsHuman(RscObjectId objectId) =>
        connection.Runtime.HumanActors.Read().Humans.Any(human => human.ObjectId == objectId);

    public bool IsHere(RscObjectId objectId, bool human)
    {
        if (location()?.Scene is not { } place)
            return false;
        return human
            ? HumanActorsHere.In(connection.Runtime.HumanActors.Read(), place).Any(state => state.ObjectId == objectId)
            : connection.Runtime.DesiredLocalObjects().Any(state =>
                state is FurnitureState or LightState or ActorState && state.ObjectId == objectId && state.Location == place);
    }
}
