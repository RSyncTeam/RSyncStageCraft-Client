using Dalamud.Bindings.ImGui;
using Dalamud.Bindings.ImGuizmo;
using RSyncStageCraft.Core.Furniture;

namespace RSyncStageCraft.Ui;

/// <summary>
/// UI 2: the gizmo's mode choice and its ImGuizmo operation, shared by
/// furniture, creatures and humans. Move and turn offers the movement arrows
/// and the facing ring together; Move and Rotate stay available. A point light
/// is always Move. No scale and no other rotation axis is ever offered.
/// </summary>
internal static class GizmoModes
{
    internal const string MoveAndTurnLabel = "Move and turn";

    /// <summary>The radio buttons on one line; <paramref name="set"/> is called only for a different mode.</summary>
    internal static void Radios(FurnitureGizmoMode current, Action<FurnitureGizmoMode> set, bool canRotate)
    {
        if (!canRotate)
        {
            // A point light has no rotation: its gizmo always moves it.
            ImGui.RadioButton("Move", true);
            return;
        }
        if (ImGui.RadioButton(MoveAndTurnLabel, current == FurnitureGizmoMode.MoveAndTurn))
            set(FurnitureGizmoMode.MoveAndTurn);
        ImGui.SameLine();
        if (ImGui.RadioButton("Move", current == FurnitureGizmoMode.Move))
            set(FurnitureGizmoMode.Move);
        ImGui.SameLine();
        if (ImGui.RadioButton("Rotate", current == FurnitureGizmoMode.Rotate))
            set(FurnitureGizmoMode.Rotate);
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
