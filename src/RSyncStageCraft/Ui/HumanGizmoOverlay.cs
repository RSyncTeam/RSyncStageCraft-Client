#if RSC_DEVELOPMENT
using System.Numerics;
using Dalamud.Bindings.ImGui;
using Dalamud.Bindings.ImGuizmo;
using Dalamud.Interface.Utility;
using Dalamud.Interface.Utility.Raii;
using RSyncStageCraft.Core.Actors.Humans;
using RSyncStageCraft.Core.Furniture;

namespace RSyncStageCraft.Ui;

/// <summary>
/// I1 (Debug only): the Move and Rotate gizmo on the owner's selected shared
/// human, over the game view, with the same camera reads and ImGuizmo binding
/// as <see cref="FurnitureGizmoOverlay"/>. It never touches a game object:
/// it reports the drag to <see cref="HumanGizmoController"/>, which sends one
/// update on release; the human host moves the human on the server's event.
/// Shown only while the host reports the human visible, it is idle, and the
/// Actors tab is open.
/// </summary>
internal sealed class HumanGizmoOverlay
{
    private readonly PluginConnection connection;
    private readonly Func<bool> windowOpen;
    private bool dragging;

    internal HumanGizmoOverlay(PluginConnection connection, Func<bool> windowOpen)
    {
        this.connection = connection;
        this.windowOpen = windowOpen;
    }

    internal void Draw()
    {
        if (connection.HumanGizmo is not { } gizmo || connection.HumanShared is not { } run)
            return;
        gizmo.Pump();
        var view = gizmo.View;
        // UI 3: Show gizmo off hides it like a closed window (an unfinished drag is discarded; nothing is sent).
        if (!connection.ShowGizmo.Shown || !windowOpen() || view.Selected is not { } selected || view.Phase == HumanGizmoPhase.Saving)
        {
            Stop(gizmo, GizmoModes.HiddenDuringDrag);
            return;
        }
        var human = connection.Runtime.HumanActors.Read().Humans.FirstOrDefault(candidate => candidate.ObjectId == selected);
        if (human is null || !HumanActorsHere.IsEditableBy(human, connection.Service.SelfUserId) ||
            run.HostStatus.Find(selected)?.Kind != HumanHostStatusKind.Visible)
        {
            Stop(gizmo, "The human is no longer shown here; the move was discarded.");
            return;
        }
        if (!FurnitureGizmoOverlay.TryReadCamera(out var camera))
        {
            Stop(gizmo, "The camera is unavailable; the move was discarded.");
            return;
        }

        var position = (view.Phase == HumanGizmoPhase.Dragging ? view.HandlePosition : null) ??
            new Vector3(human.Position.X, human.Position.Y, human.Position.Z);
        var yaw = (view.Phase == HumanGizmoPhase.Dragging ? view.HandleYaw : null) ?? human.Yaw;
        var matrix = GizmoCameraMath.Compose(position, Quaternion.CreateFromAxisAngle(Vector3.UnitY, yaw));
        var cameraView = camera.View;
        var cameraProjection = camera.Projection;

        using (ImRaii.PushStyle(ImGuiStyleVar.WindowPadding, Vector2.Zero))
        {
            ImGuiHelpers.ForceNextWindowMainViewport();
            ImGui.SetNextWindowPos(camera.ViewportPosition);
            ImGui.SetNextWindowSize(camera.ViewportSize);
            const ImGuiWindowFlags flags =
                ImGuiWindowFlags.NoInputs | ImGuiWindowFlags.NoNav | ImGuiWindowFlags.NoDecoration |
                ImGuiWindowFlags.NoBackground | ImGuiWindowFlags.NoSavedSettings |
                ImGuiWindowFlags.NoFocusOnAppearing | ImGuiWindowFlags.NoBringToFrontOnFocus;
            if (ImGui.Begin("RSyncStageCraft human gizmo###RSyncStageCraftHumanGizmo", flags))
            {
                var gizmoId = (int)ImGui.GetID($"rsc-human-{selected.Value:N}");
                ImGuizmo.SetID(gizmoId);
                ImGuizmo.SetDrawlist(ImGui.GetBackgroundDrawList());
                ImGuizmo.SetOrthographic(camera.Orthographic);
                ImGuizmo.SetRect(camera.ViewportPosition.X, camera.ViewportPosition.Y,
                    camera.ViewportSize.X, camera.ViewportSize.Y);
                ImGuizmo.BeginFrame();
                ImGuizmo.Enable(true);
                // A human turns around the vertical axis only (yaw).
                var operation = GizmoModes.Operation(view.Mode, canRotate: true);
                var changed = ImGuizmo.Manipulate(
                    ref cameraView.M11, ref cameraProjection.M11, operation, ImGuizmoMode.World, ref matrix.M11);
                var inUse = ImGuizmo.IsUsing();
                if (inUse || ImGuizmo.IsOver())
                    ImGui.SetNextFrameWantCaptureMouse(true);
                if ((changed || inUse) && !dragging && view.Phase == HumanGizmoPhase.Idle)
                {
                    dragging = true;
                    gizmo.BeginDrag(human);
                }
                if (changed && dragging && GizmoCameraMath.TryDecompose(matrix, out var newPosition, out var newRotation))
                    gizmo.Drag(newPosition, newRotation);
                if (dragging && !inUse)
                {
                    dragging = false;
                    gizmo.EndDrag();
                }
                ImGuizmo.SetID(-1);
            }
            ImGui.End();
        }
    }

    /// <summary>Discards a drag in progress (nothing is sent).</summary>
    internal void Cancel(string reason)
    {
        dragging = false;
        connection.HumanGizmo?.Cancel(reason);
    }

    private void Stop(HumanGizmoController gizmo, string reason)
    {
        if (!dragging)
            return;
        dragging = false;
        gizmo.Cancel(reason);
    }
}
#endif
