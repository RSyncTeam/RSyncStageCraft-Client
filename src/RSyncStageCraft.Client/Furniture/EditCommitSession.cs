using RSyncStageCraft.Core.Protocol;

namespace RSyncStageCraft.Core.Furniture;

/// <summary>
/// UI 3 r1: what an edit of a typed field, value bar or scrub field was made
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
/// UI 3 r2: one frame of an editor's own fields, read after they were drawn:
/// the field whose value changed (if any), the fields still active (typing,
/// dragging, a colour picker held), the fields under the pointer, and whether
/// Escape was pressed. Field ids are the editor's own; other controls never
/// appear here. UI 3 r3: <c>Wheel</c> is true only when the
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
    /// <summary>Nothing to send this frame.</summary>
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
/// UI 3 r1 and r2: apply-on-release for one editor's fields, replacing Apply
/// and Reset. An edit opens on the first change of one field and records that
/// field and its <see cref="EditContext"/>.
/// <para>
/// Cancellation always comes before completion: unload (<see cref="Close"/>);
/// an editor that was not drawn (hidden, collapsed, closed, another tab, or
/// locked) since the last <see cref="Observe"/>; a connection or session
/// change, a selection or scene change, a history clear or a newer revision of
/// the object; then Escape. <see cref="Observe"/> runs once per frame before
/// any editor is drawn, so an edit never survives a frame in which its
/// editor did not run, and Escape is read in every frame the edit can commit.
/// </para>
/// <para>
/// Completion is the edited field's own: it is complete when that field is no
/// longer active (Enter, Tab, clicking away, releasing its drag) and, after an
/// actual mouse-wheel change of that field, once the pointer has left it. A
/// final value reported on Enter with the pointer still over the field is
/// not a wheel change, so it commits at once. Another field
/// becoming active (Tab) does not hold it back, and a change in another field
/// is never merged into it: that change is dropped from the draft until the
/// committed update is answered. ImGui's deactivated-after-edit flag and
/// "any item active" are not used. This type sends nothing.
/// </para>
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
