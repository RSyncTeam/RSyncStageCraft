using RSyncStageCraft.Core.Protocol;

namespace RSyncStageCraft.Core.Furniture;

/// <summary>
/// What an edit of a typed field, value bar or scrub field was made
/// in: the object, its scene, the signed-in connection's serial, the history
/// generation and the object's revision when the edit began. Any difference
/// cancels the edit.
/// </summary>
public readonly record struct EditContext(
    RscObjectId ObjectId,
    SceneLocation? Scene,
    long Session,
    long Generation,
    ObjectRevision Revision);

/// <summary>
/// One frame of an editor's own fields, read after they were drawn:
/// the field whose value changed (if any), the fields still active (typing,
/// dragging, a colour picker held), the fields under the pointer, and whether
/// Escape was pressed. Field ids are the editor's own; other controls never
/// appear here. <c>Wheel</c> is true only when the
/// changed value came from a mouse-wheel step of that field, never because
/// a value was reported while the field was inactive (Enter).
/// </summary>
public readonly record struct EditSignals(
    string? Changed,
    IReadOnlyCollection<string> Active,
    IReadOnlyCollection<string> Hovered,
    bool Escape,
    bool Wheel);

public enum EditDecision
{
    None,
    /// <summary>The edit is complete: send exactly one update through the existing apply path.</summary>
    Commit,
    /// <summary>The edit is cancelled: show the shared values again and send nothing.</summary>
    Discard,
}

/// <summary>
/// The result of one frame: what to do, and whether this frame's changed
/// value belongs to the edit (only then does the caller put it in its draft).
/// </summary>
public readonly record struct EditStep(EditDecision Decision, bool ApplyChange)
{
    public static readonly EditStep Nothing = new(EditDecision.None, false);
    public static readonly EditStep Cancelled = new(EditDecision.Discard, false);
}

/// <summary>
/// Track the first changed field and its <see cref="EditContext"/>. Call <see cref="Observe"/> before drawing
/// each frame. Cancel before considering completion on unload, a missed draw, connection or session change,
/// selection or scene change, history reset, a newer revision or Escape.
/// <para>Complete when that field loses activity. A wheel edit also waits for pointer exit. Enter alone can
/// commit while hovered. Tab may activate another field, so global activity and ImGui deactivation flags
/// cannot decide completion. Ignore other changes until the commit is answered. The caller sends the
/// update.</para>
/// </summary>
public sealed class EditCommitSession
{
    private EditContext? open;
    private string? field;
    private bool wheel;
    private bool stepped;

    public bool IsOpen => open is not null;

    /// <summary>The field being edited, while an edit is open.</summary>
    public string? Field => this.field;

    /// <summary>
    /// Once per frame, before any editor is drawn, with the selected object's
    /// current context (null when nothing is selected, not connected or
    /// unloading). True when an open edit was cancelled, because its editor
    /// was not drawn in the previous frame or its context changed: the caller
    /// resets its draft. Sends nothing.
    /// </summary>
    public bool Observe(EditContext? current)
    {
        var drawn = stepped;
        stepped = false;
        if (open is not { } started || (drawn && current == started))
            return false;
        Close();
        return true;
    }

    /// <summary>After the editor's fields were drawn, in every frame the editor is drawn and unlocked.</summary>
    public EditStep Step(EditContext current, EditSignals signals)
    {
        ArgumentNullException.ThrowIfNull(signals.Active);
        ArgumentNullException.ThrowIfNull(signals.Hovered);
        stepped = true;
        if (open is { } started && current != started)
        {
            Close();
            return EditStep.Cancelled;
        }

        bool apply;
        if (open is null)
        {
            if (signals.Changed is not { } changed)
                return EditStep.Nothing;
            if (signals.Escape)
                return EditStep.Cancelled;
            open = current;
            field = changed;
            wheel = signals.Wheel;
            apply = true;
        }
        else
        {
            if (signals.Escape)
            {
                Close();
                return EditStep.Cancelled;
            }
            apply = signals.Changed == field;
            if (apply && signals.Wheel)
                wheel = true;
        }

        if (signals.Active.Contains(field!) || (wheel && signals.Hovered.Contains(field!)))
            return new(EditDecision.None, apply);
        Close();
        return new(EditDecision.Commit, apply);
    }

    /// <summary>Drops an open edit (unload, or the edit was just sent). Sends nothing.</summary>
    public void Close()
    {
        open = null;
        field = null;
        wheel = false;
    }
}
