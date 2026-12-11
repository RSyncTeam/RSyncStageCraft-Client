using System.Numerics;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface.Utility.Raii;
using RSyncStageCraft.Core.Furniture;
using RSyncStageCraft.Core.Protocol;
using RSyncStageCraft.Core.Actors.Humans;

namespace RSyncStageCraft.Ui;

/// <summary>UI 2: what an actor's status dot shows.</summary>
internal enum ActorDotKind
{
    /// <summary>Green: drawn on this client.</summary>
    Visible,
    /// <summary>Yellow: being drawn, or another attempt is scheduled.</summary>
    Loading,
    /// <summary>Red: not drawn on this client (unsupported, failed, stopped, removed or hidden).</summary>
    NotVisible,
}

/// <summary>UI 2: one actor's status dot and the reason shown on hover and on its selected heading.</summary>
internal readonly record struct ActorDot(ActorDotKind Kind, string Reason);

/// <summary>
/// UI 2: the status dot drawn before each actor's name. It only reads what
/// the hosts already report for that one object (the drawn check, the
/// not-drawn reports, the human host's status); it never asks a host to do
/// anything.
/// </summary>
internal static class ActorStatusDots
{
    internal const string VisibleReason = "Visible on this client.";
    internal const string LoadingReason = "Being drawn on this client.";
    private const float Radius = 4.5f;
    private static readonly Vector4 Green = new(0.45f, 0.85f, 0.45f, 1f);
    private static readonly Vector4 Yellow = new(0.95f, 0.8f, 0.35f, 1f);
    private static readonly Vector4 Red = new(0.95f, 0.45f, 0.4f, 1f);

    /// <summary>
    /// A non-human: hidden by this client's suppression is red with that
    /// notice; drawn is green; a retrying report is yellow and a permanent or
    /// failed report red, each with its own reason; otherwise yellow (not
    /// drawn yet, nothing reported).
    /// </summary>
    internal static ActorDot ForNonHuman(bool drawn, FurnitureUnsupportedReport? report, string? hidden) =>
        hidden is not null ? new(ActorDotKind.NotVisible, hidden)
        : drawn ? new(ActorDotKind.Visible, VisibleReason)
        : report is { Kind: LocalObjectReportKind.Retrying } retrying ? new(ActorDotKind.Loading, retrying.Reason)
        : report is { } failed ? new(ActorDotKind.NotVisible, failed.Reason)
        : new(ActorDotKind.Loading, LoadingReason);

    /// <summary>The not-drawn report for one object, if this client lists one.</summary>
    internal static FurnitureUnsupportedReport? ReportFor(IReadOnlyList<FurnitureUnsupportedReport>? reports, RscObjectId objectId) =>
        reports?.FirstOrDefault(report => report.ObjectId == objectId);

    /// <summary>A human, from the human host's own status: Visible green, Stopped or Removed red, anything else yellow.</summary>
    internal static ActorDot ForHuman(HumanHostObjectStatus? status) => new(
        status?.Kind switch
        {
            HumanHostStatusKind.Visible => ActorDotKind.Visible,
            HumanHostStatusKind.Stopped or HumanHostStatusKind.Removed => ActorDotKind.NotVisible,
            _ => ActorDotKind.Loading,
        },
        HumanHostStatus.Notice(status));

    internal static Vector4 Color(ActorDotKind kind) => kind switch
    {
        ActorDotKind.Visible => Green,
        ActorDotKind.NotVisible => Red,
        _ => Yellow,
    };

    /// <summary>Draws the dot at the cursor (the reason as its tooltip) and keeps the line open for the name.</summary>
    internal static void Draw(ActorDot dot, float rowHeight)
    {
        var start = ImGui.GetCursorScreenPos();
        var size = new Vector2(Radius * 2 + 4f, rowHeight);
        ImGui.GetWindowDrawList().AddCircleFilled(start + new Vector2(Radius + 2f, rowHeight / 2), Radius,
            ImGui.GetColorU32(Color(dot.Kind)));
        ImGui.Dummy(size);
        if (ImGui.IsItemHovered())
            ImGui.SetTooltip(dot.Reason);
        ImGui.SameLine();
    }

    /// <summary>The selected actor's reason, under its heading.</summary>
    internal static void DrawReason(ActorDot dot)
    {
        ImGui.PushTextWrapPos(0f);
        ImGui.TextColored(Color(dot.Kind), dot.Reason);
        ImGui.PopTextWrapPos();
    }
}

/// <summary>
/// UI 2: two-click actor deletion. Delete arms the confirmation for one
/// object in one scene; Confirm delete sends the existing delete; Cancel, a
/// different selection or a scene change disarms it. Only the owner's own
/// editor draws it, so the ownership checks are the existing ones (and the
/// server's refusal stays authoritative).
/// UI 2 r1: the selection is also observed every frame by
/// <see cref="ObserveSelection"/>, whether or not the editor is drawn, so a
/// selection change made while the editor is hidden (Scene here selecting
/// furniture, a deselect) disarms it before the actor is shown again.
/// UI 2 r2: the observation also disarms when the armed target is no longer
/// in the current scene's snapshot, even while the cached selection id is
/// unchanged (the actor was removed while its editor was hidden).
/// OC (design r2): a session change (a reconnect or another sign-in, seen as
/// a new <c>SessionSerial</c>) also disarms, even while the object stays
/// desired and selected in Object controls.
/// </summary>
internal sealed class ActorDeleteConfirmation
{
    internal const string DeleteLabel = "Delete";
    internal const string ConfirmLabel = "Confirm delete";
    internal const string CancelLabel = "Cancel";

    private RscObjectId? armed;
    private SceneLocation? armedScene;
    private RscObjectId? observed;
    private SceneLocation? observedScene;
    private long? observedSession;

    /// <summary>The object waiting for Confirm delete, if any.</summary>
    internal RscObjectId? Armed => armed;

    /// <summary>Every frame, with the current selection and scene: anything else disarms.</summary>
    internal void Sync(RscObjectId? selected, SceneLocation? scene)
    {
        if (armed is not null && (armed != selected || armedScene != scene))
            Disarm();
    }

    /// <summary>
    /// The selection-change path, every frame from the plugin's draw (not
    /// only while the editor is drawn): any change of this gizmo's selection
    /// or of the scene since the last frame disarms, and so does a selected
    /// target that is not in the current scene's snapshot
    /// (<paramref name="targetHere"/> false). OC: so does a change of
    /// <paramref name="session"/> (the connection's session serial) since the
    /// last observation.
    /// </summary>
    internal void ObserveSelection(RscObjectId? selected, SceneLocation? scene, bool targetHere, long session)
    {
        if (selected != observed || scene != observedScene || !targetHere ||
            (observedSession is { } before && before != session))
            Disarm();
        observed = selected;
        observedScene = scene;
        observedSession = session;
    }

    /// <summary>The first click: arms for this object here.</summary>
    internal void Arm(RscObjectId objectId, SceneLocation? scene)
    {
        armed = objectId;
        armedScene = scene;
        observed = objectId;
        observedScene = scene;
    }

    internal void Disarm()
    {
        armed = null;
        armedScene = null;
    }

    /// <summary>Draws Delete, or Confirm delete and Cancel; true once on Confirm delete (then disarmed).</summary>
    internal bool Draw(RscObjectId objectId, SceneLocation? scene)
    {
        Sync(objectId, scene);
        if (armed != objectId)
        {
            if (ImGui.Button(DeleteLabel))
                Arm(objectId, scene);
            return false;
        }
        var confirmed = false;
        using (ImRaii.PushColor(ImGuiCol.Button, new Vector4(0.6f, 0.2f, 0.2f, 1f)))
        {
            if (ImGui.Button(ConfirmLabel))
                confirmed = true;
        }
        ImGui.SameLine();
        if (ImGui.Button(CancelLabel))
            Disarm();
        if (confirmed)
            Disarm();
        return confirmed;
    }
}
