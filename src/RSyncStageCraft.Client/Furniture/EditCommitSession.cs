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
/// One frame of an editor's fields, read after they were drawn: a value
/// changed, Escape was pressed, any item is still active (typing, dragging,
/// a colour picker), and the pointer is over a scrub field.
/// </summary>
public readonly record struct EditSignals(bool Changed, bool Escape, bool Interacting, bool Hovering);

public enum EditDecision
{
    /// <summary>Nothing to do this frame.</summary>
    None,
    /// <summary>The edit is complete: send exactly one update through the existing apply path.</summary>
    Commit,
    /// <summary>The edit is cancelled: show the shared values again and send nothing.</summary>
    Discard,
}

/// <summary>
/// UI 3 r1: apply-on-release for one editor's fields, replacing Apply and
/// Reset. An edit opens on the first change and records its
/// <see cref="EditContext"/>. Cancellation always comes before completion,
/// in this order: unload (<see cref="Close"/>), a connection or session
/// change, a selection or scene change, a history clear or a newer revision
/// of the object (<see cref="Observe"/>, called every frame even while the
/// editor is hidden), then Escape. Only then is the edit complete: when no
/// item is active any more (Enter, Tab, clicking away, releasing a bar or
/// scrub drag) and, after a mouse-wheel change, once the pointer has left the
/// field. Completion never relies on ImGui's deactivated-after-edit flag.
/// This type sends nothing; the caller makes the one apply call on
/// <see cref="EditDecision.Commit"/>.
/// </summary>
public sealed class EditCommitSession
{
    private EditContext? open;
    private bool wheel;

    public bool IsOpen => open is not null;

    /// <summary>
    /// Every frame, with the selected object's current context (null when
    /// nothing is selected, not connected or unloading). True when an open
    /// edit was cancelled: the caller resets its draft. Sends nothing.
    /// </summary>
    public bool Observe(EditContext? current)
    {
        if (open is not { } started || current == started)
            return false;
        Close();
        return true;
    }

    /// <summary>After the editor's fields were drawn this frame.</summary>
    public EditDecision Step(EditContext current, EditSignals signals)
    {
        if (Observe(current))
            return EditDecision.Discard;
        if (open is null)
        {
            if (!signals.Changed)
                return EditDecision.None;
            if (signals.Escape)
                return EditDecision.Discard;
            open = current;
            wheel = !signals.Interacting;
        }
        else if (signals.Changed && !signals.Interacting)
        {
            wheel = true;
        }

        if (signals.Escape)
        {
            Close();
            return EditDecision.Discard;
        }
        if (signals.Interacting || (wheel && signals.Hovering))
            return EditDecision.None;
        Close();
        return EditDecision.Commit;
    }

    /// <summary>Drops an open edit (unload, or the edit was just sent). Sends nothing.</summary>
    public void Close()
    {
        open = null;
        wheel = false;
    }
}
