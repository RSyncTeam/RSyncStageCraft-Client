using System.Numerics;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface.Utility;
using Dalamud.Interface.Utility.Raii;
using RSyncStageCraft.Core.Actors.Humans;
using RSyncStageCraft.Core.Furniture;

namespace RSyncStageCraft.Ui;

/// <summary>
/// I1: the Move and Rotate gizmo on the owner's selected shared
/// human, over the game view, with the same camera reads and ImGuizmo binding
/// as <see cref="FurnitureGizmoOverlay"/>. It never touches a game object:
/// it reports the drag to <see cref="HumanGizmoController"/>, which sends one
/// update on release; the human host moves the human on the server's event.
/// Shown only while the host reports the human visible, it is idle, and
/// Object controls is open on it (OC, design r2, 3.3a). It reaches ImGuizmo
/// only through <see cref="IGizmoNative"/>; on a press claimed by RSC's own
/// windows while it is not dragging it makes no ImGuizmo call that frame
/// (<see cref="GizmoInputClaim"/>), after its pump and every existing stop
/// check; it never disables ImGuizmo.
/// </summary>
internal sealed unsafe class HumanGizmoOverlay
{
    private readonly PluginConnection connection;
    private readonly Func<bool> windowOpen;
    private readonly Func<bool> claimedPress;
    private readonly IGizmoNative native;
    private bool dragging;

    /// <param name="windowOpen">Whether the gizmo is shown (Object controls open on the selection).</param>
    /// <param name="claimedPress">Whether this frame's left press is claimed by RSC's windows (the plugin's pre-pass).</param>
    internal HumanGizmoOverlay(PluginConnection connection, Func<bool> windowOpen, Func<bool> claimedPress, IGizmoNative? native = null)
    {
        this.connection = connection;
        this.windowOpen = windowOpen;
        this.claimedPress = claimedPress;
        this.native = native ?? DalamudGizmoNative.Instance;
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
        // OC (Codex finding 1): a claimed press while idle makes no ImGuizmo call this frame (the pump and every
        // stop and cancel check above have run); returned before the style push and the next-window calls.
        if (GizmoInputClaim.SkipGizmo(claimedPress(), dragging))
            return;

        var position = (view.Phase == HumanGizmoPhase.Dragging ? view.HandlePosition : null) ??
            new Vector3(human.Position.X, human.Position.Y, human.Position.Z);
        var yaw = (view.Phase == HumanGizmoPhase.Dragging ? view.HandleYaw : null) ?? human.Yaw;
        var matrix = GizmoCameraMath.Compose(position, Quaternion.CreateFromAxisAngle(Vector3.UnitY, yaw));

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
                // A human turns around the vertical axis only (yaw).
                var operation = GizmoModes.Operation(view.Mode, canRotate: true);
                // The same calls as before, in the same order, through the seam.
                var pass = GizmoPass.Run(native, gizmoId, (nint)ImGui.GetBackgroundDrawList().Handle, camera, (int)operation, ref matrix);
                var changed = pass.Changed;
                var inUse = pass.InUse;
                if (pass.UsedOrHovered)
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
