using Dalamud.Bindings.ImGui;
using Dalamud.Bindings.ImGuizmo;
using RSyncStageCraft.Core.Furniture;

namespace RSyncStageCraft.Ui;

/// <summary>
/// UI 3: one Show gizmo toggle for every editor (furniture, lights,
/// creatures and humans, in their tabs and in Scene here) instead of the mode
/// radios. The gizmos are composed in the combined mode (see
/// <see cref="PluginConnection"/>): shown, a gizmo offers the movement arrows
/// and the facing ring together; a point light only moves. Hiding it during a
/// drag discards the unfinished drag (the overlays cancel; nothing is sent);
/// an update already sent keeps its normal outcome. The toggle itself never
/// redraws, respawns or sends anything. No scale and no other rotation axis
/// is ever offered.
/// </summary>
internal static class GizmoModes
{
    internal const string ShowGizmoLabel = "Show gizmo";
    internal const string HiddenText = "The gizmo is hidden. The typed fields still work.";
    internal const string HiddenDuringDrag = "The gizmo was hidden; the move was discarded.";

    /// <summary>The mode every gizmo controller is composed with: arrows and the facing ring together.</summary>
    internal const FurnitureGizmoMode ComposedMode = FurnitureGizmoMode.MoveAndTurn;

    /// <summary>The Show gizmo checkbox and what the shown gizmo does.</summary>
    internal static void Toggle(GizmoToggle toggle, bool canRotate)
    {
        var shown = toggle.Shown;
        if (ImGui.Checkbox(ShowGizmoLabel, ref shown))
            toggle.Shown = shown;
        ImGui.SameLine();
        ImGui.TextDisabled(!toggle.Shown ? HiddenText
            : canRotate ? "Arrows move it; the ring turns it." : "Arrows move it (a light has no facing).");
    }

    /// <summary>The ImGuizmo operation: arrows, the vertical-axis ring, or both; a light only moves.</summary>
    internal static ImGuizmoOperation Operation(FurnitureGizmoMode mode, bool canRotate) =>
        !canRotate ? ImGuizmoOperation.Translate : mode switch
        {
            FurnitureGizmoMode.Rotate => ImGuizmoOperation.RotateY,
            FurnitureGizmoMode.MoveAndTurn => ImGuizmoOperation.Translate | ImGuizmoOperation.RotateY,
            _ => ImGuizmoOperation.Translate,
        };
}

/// <summary>UI 3: whether the gizmo overlays are drawn (UI state only; shown by default, for this session).</summary>
internal sealed class GizmoToggle
{
    private volatile bool shown = true;

    internal bool Shown
    {
        get => shown;
        set => shown = value;
    }
}
