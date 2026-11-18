using Dalamud.Bindings.ImGui;
using Dalamud.Interface.Utility.Raii;
using RSyncStageCraft.Core.Furniture;
using RSyncStageCraft.Core.Protocol;

namespace RSyncStageCraft.Ui;

/// <summary>
/// UI 3 r1: what the furniture, light, non-human and human editors share for
/// apply-on-release and Undo/Redo. Nothing here sends anything by itself: a
/// commit, Undo or Redo is one existing apply call, made by the editor.
/// </summary>
internal static class EditControls
{
    internal const string UndoLabel = "Undo";
    internal const string RedoLabel = "Redo";
    internal const string EditHint = "Saved when you finish a field (Enter, Tab, clicking away or letting go). Esc cancels.";

    /// <summary>
    /// The selected object's edit context (<see cref="EditContext"/>), or null
    /// when nothing of this editor's kind is selected here, or not connected.
    /// </summary>
    internal static EditContext? ContextOf(PluginConnection connection, AuthoritativeObjectState? state, SceneLocation? scene)
    {
        var session = connection.Service.SessionSerial;
        return state is null || scene is null || session == 0
            ? null
            : new EditContext(state.ObjectId, scene, session, connection.History.Generation, state.Revision);
    }

    /// <summary>This frame's field signals, read right after the editor's fields were drawn.</summary>
    internal static EditSignals Signals(bool changed) =>
        new(changed, ImGui.IsKeyPressed(ImGuiKey.Escape), ImGui.IsAnyItemActive(), ScrubControls.AnyHovered);

    /// <summary>
    /// Undo and Redo for the selected object, in its action row. Each is
    /// offered only at exactly the history's expected head (see
    /// <see cref="TransformHistory.Offer"/>). On a press, <paramref name="discard"/>
    /// drops any unfinished field edit, then <paramref name="send"/> makes the
    /// one existing apply call with the current state as its basis.
    /// </summary>
    internal static void DrawHistory(PluginConnection connection, AuthoritativeObjectState current, bool locked,
        Action discard, Func<ObjectTransform, EditOrigin, bool> send)
    {
        var history = connection.History;
        var offer = history.Offer(current);
        using (ImRaii.Disabled(locked || !offer.CanUndo))
        {
            if (ImGui.Button(UndoLabel))
                Begin(EditOrigin.Undo);
        }
        ImGui.SameLine();
        using (ImRaii.Disabled(locked || !offer.CanRedo))
        {
            if (ImGui.Button(RedoLabel))
                Begin(EditOrigin.Redo);
        }

        void Begin(EditOrigin origin)
        {
            discard();
            if (history.TryBegin(origin, current, out var target) && !send(target, origin))
                history.NotSent();
        }
    }

    /// <summary>Why the selected object's history was just dropped, if it was.</summary>
    internal static void DrawNotice(PluginConnection connection, RscObjectId objectId)
    {
        if (connection.History.NoticeFor(objectId) is { } text)
            ImGui.TextDisabled(text);
    }
}
