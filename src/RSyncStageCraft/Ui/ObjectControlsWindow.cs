using System.Numerics;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface.Utility;
using Dalamud.Interface.Utility.Raii;
using Dalamud.Interface.Windowing;
using RSyncStageCraft.Adapters;
using RSyncStageCraft.Core.Actors.Humans;
using RSyncStageCraft.Core.Furniture;
using RSyncStageCraft.Core.Lights;
using RSyncStageCraft.Core.Protocol;
using RSyncStageCraft.Core.Receiver;

namespace RSyncStageCraft.Ui;

/// <summary>
/// OC (design r2, section 3): the floating Object controls window for the
/// selected object. It draws the selected object's existing editor
/// (<see cref="ActorWindow.DrawSelectedHere"/> for a human or a non-human,
/// <see cref="FurnitureWindow.DrawSelectedHere"/> for a furnishing or a
/// light), once per frame; the tabs show "Editing in Object controls"
/// instead. It adds no edit path, no send and no ownership rule.
/// <para>
/// Its open state follows the selection (<see cref="SelectionCoordinator"/>),
/// whether or not the main window is open. Its own Close, drawn first and
/// acted on at the mouse-down, cancels the owning editor's open edit and
/// resets its draft before any editor is drawn, then deselects in that
/// frame; Esc closes it through Dalamud, and <see cref="OnClose"/> deselects
/// in the next frame without drawing it. Its title-bar X is not offered: a
/// mouse-down on it would make a typed field inactive, which completes its
/// edit, before the window closed.
/// </para>
/// <para>
/// It is placed each frame beside its target, outside the gizmo's area
/// (<see cref="ObjectControlsPlacement"/>), from the rectangle the plugin's
/// pre-pass fixed for this frame (<see cref="Prepare"/>), so the overlays'
/// input claim tests the rectangle that is drawn. It holds still while
/// hovered, while one of its items is active or while one of its popups is
/// open, and while the player drags it.
/// </para>
/// </summary>
internal sealed class ObjectControlsWindow : Window
{
    internal const string Title = "Object controls";
    internal const string CloseLabel = "Close";
    internal const string OpenInTabLabel = "Open in its tab";
    internal const string OffScreenText = "The selected object is off screen.";
    internal const string NothingSelected = "Nothing is selected.";

    /// <summary>The first size of each opening, before the global scale (Dalamud applies it).</summary>
    internal static readonly Vector2 FirstSize = new(390, 470);

    private const ImGuiWindowFlags BaseFlags = ImGuiWindowFlags.NoSavedSettings | ImGuiWindowFlags.NoCollapse;

    private readonly PluginConnection connection;
    private readonly SelectionCoordinator selection;
    private readonly ActorWindow actors;
    private readonly FurnitureWindow furniture;
    private readonly MainWindowNavigation navigation;
    private readonly Action openMainWindow;
    private readonly RscWindowTracker windows;
    private readonly ObjectControlsPlacement placement = new();
    private (RscObjectId Target, Vector2 Position)? prepared;
    private int cameraFrame = -1;
    private RscObjectId? cameraTarget;
    private (Vector2? Screen, bool Ready, ScreenRect Viewport, float? Radius) projected;
    private bool scrubHovered;

    internal ObjectControlsWindow(PluginConnection connection, SelectionCoordinator selection, ActorWindow actors,
        FurnitureWindow furniture, MainWindowNavigation navigation, Action openMainWindow, RscWindowTracker windows)
        : base(Title + "###RSyncStageCraftObjectControls", BaseFlags)
    {
        this.connection = connection;
        this.selection = selection;
        this.actors = actors;
        this.furniture = furniture;
        this.navigation = navigation;
        this.openMainWindow = openMainWindow;
        this.windows = windows;
        // Its own Close is drawn first in its content; Esc closes it through Dalamud.
        ShowCloseButton = false;
        RespectCloseHotkey = true;
        AllowPinning = false;
        // A click-through window could not be focused or clicked.
        AllowClickthrough = false;
        // No title-bar menu popup on it.
        AllowBackgroundBlur = false;
        Size = FirstSize;
        SizeCondition = ImGuiCond.Appearing;
        PositionCondition = ImGuiCond.Always;
        // The editors' fields are 330 px wide, plus padding.
        SizeConstraints = new WindowSizeConstraints
        {
            MinimumSize = new Vector2(360, 160),
            MaximumSize = new Vector2(900, 1400),
        };
    }

    /// <summary>OC-1: the overlays' visibility, from this window's open state only (<see cref="GizmoVisibility"/>).</summary>
    internal bool GizmoShown => GizmoVisibility.Shown(IsOpen);

    /// <summary>The placement model (tests and the pre-pass read it).</summary>
    internal ObjectControlsPlacement Placement => placement;

    /// <summary>This frame's rectangle, as the pre-pass fixed it, or null (closed, being dragged, or not prepared).</summary>
    internal ScreenRect? PreparedRect => prepared is { } fixedHere ? ScreenRect.Of(fixedHere.Position, PlacementSize()) : null;

    /// <summary>
    /// The plugin's pre-pass, after the per-frame checks and before the
    /// overlays: fixes this frame's position for the selected target, so the
    /// input claim tests the rectangle that is drawn.
    /// </summary>
    internal void Prepare()
    {
        prepared = null;
        if (!IsOpen || selection.Selected is not { } target)
            return;
        placement.Follow(target);
        if (ObserveDrag(target))
            return;
        prepared = (target, PlaceNow(target));
    }

    public override void PreDraw()
    {
        Flags = scrubHovered ? BaseFlags | ImGuiWindowFlags.NoScrollWithMouse : BaseFlags;
        PositionCondition = ImGuiCond.Always;
        if (selection.Selected is not { } target)
        {
            Position = null;
            return;
        }
        placement.Follow(target);
        // A stored Position with Always is applied every frame and would pin the window while the player drags it.
        if (ObserveDrag(target))
        {
            Position = null;
            return;
        }
        // Opened by a row click during the windows' draw, or the target changed after the pre-pass: place it here.
        Position = prepared is { } fixedHere && fixedHere.Target == target ? fixedHere.Position : PlaceNow(target);
    }

    public override void Draw()
    {
        windows.Record(RscWindowTracker.ObjectControls, ImGuiWindowState.CurrentWindow(), ImGui.GetWindowPos(), ImGui.GetWindowSize());
        ScrubControls.BeginFrame();
        try
        {
            // First, before any editor field: a press on Close cancels and deselects in this frame.
            if (ClosePressed())
                return;
            // Re-checked here: the main window's tab change can clear the selection in this frame.
            if (selection.Selected is not { } target)
            {
                ImGui.TextDisabled(NothingSelected);
                return;
            }
            var human = selection.SelectedIsHuman;
            var state = human ? null : StateOf(target);
            DrawIdentity(target, human, state);
            if (placement.OffScreen)
                ImGui.TextDisabled(OffScreenText);
            if (ImGui.SmallButton(OpenInTabLabel + "##rsc-object-controls-tab"))
                OpenInTab(target, human || state is ActorState);
            if (ImGui.IsItemHovered())
                ImGui.SetTooltip("Shows this object in its own tab of the main window.");
            ImGui.Separator();
            using var id = ImRaii.PushId("rsc-object-controls-editor");
            if (human || state is ActorState)
                actors.DrawSelectedHere();
            else
                furniture.DrawSelectedHere();
        }
        finally
        {
            scrubHovered = ScrubControls.AnyHovered;
        }
    }

    /// <summary>
    /// After a Dalamud close only (Esc, or the gamepad's cancel on the
    /// focused window): every coordinator close has already cleared the
    /// selection. No editor was drawn since the press.
    /// </summary>
    public override void OnClose()
    {
        if (selection.Selected is not null)
            CloseNow();
        prepared = null;
        base.OnClose();
    }

    /// <summary>
    /// The Close button, acted on at the mouse-down (the press frame), also
    /// while a typed field is still the active item (a plain hover test is
    /// false then and the click would complete the edit). An open popup still
    /// blocks it: that click closes the popup.
    /// </summary>
    private bool ClosePressed()
    {
        ImGui.Button(CloseLabel + "##rsc-object-controls-close");
        if (!(ImGui.IsItemHovered(ImGuiHoveredFlags.AllowWhenBlockedByActiveItem) && ImGui.IsMouseClicked(ImGuiMouseButton.Left)))
            return false;
        CloseNow();
        return true;
    }

    /// <summary>The owning editor's open edit is cancelled and its draft reset, then the selection is cleared.</summary>
    private void CloseNow()
    {
        if (selection.Selected is { } target)
        {
            if (selection.SelectedIsHuman || StateOf(target) is ActorState)
                actors.DiscardEdits();
            else
                furniture.DiscardEdits();
        }
        selection.Select(null);
    }

    /// <summary>"Open in its tab": the main window (opened if closed) on the object's tab, with the object still selected.</summary>
    private void OpenInTab(RscObjectId target, bool actor)
    {
        openMainWindow();
        navigation.RequestSelect(actor ? MainTab.Actors : MainTab.FurnitureAndLights, target);
    }

    // ---- Identity line ---------------------------------------------------

    private void DrawIdentity(RscObjectId target, bool human, AuthoritativeObjectState? state)
    {
        var self = connection.Service.SelfUserId;
        if (human)
        {
            var shown = connection.Runtime.HumanActors.Read().Humans.FirstOrDefault(candidate => candidate.ObjectId == target);
            var status = connection.HumanShared?.HostStatus.Find(target);
            var dot = ActorStatusDots.ForHuman(status);
            ActorStatusDots.Draw(dot, ImGui.GetTextLineHeight());
            var owner = shown is null ? string.Empty
                : HumanActorsHere.IsEditableBy(shown, self) ? " · yours" : $" · owned by {HumanActorsHere.OwnerLabel(shown)}";
            ImGui.TextUnformatted($"Human · {(shown is null ? "?" : connection.HumanLooks.NameOf(shown.AppearanceBundleId))}{owner}");
            // TP (Codex finding 3): the download bar first, then the stage line below it.
            if (status is { Kind: HumanHostStatusKind.Preparing, Download: { } download })
                DrawDownload(download);
            ActorStatusDots.DrawReason(dot);
            return;
        }
        switch (state)
        {
            case ActorState actor:
            {
                var dot = ActorStatusDots.ForNonHuman(connection.Objects.IsDrawn(actor.ObjectId),
                    ActorStatusDots.ReportFor(connection.Objects.Actors?.Unsupported, actor.ObjectId), ActorNotices.Hidden(connection.CurrentSuppression));
                ActorStatusDots.Draw(dot, ImGui.GetTextLineHeight());
                var name = connection.ActorCatalog.TryGet(actor.BNpcBaseId, out var entry) ? entry.DisplayName : $"Creature #{actor.BNpcBaseId}";
                var owner = ActorOwnership.IsEditableBy(actor, self) ? "yours" : $"owned by {ActorOwnership.OwnerLabel(actor, connection.Service.OwnerDisplayName)}";
                ImGui.TextUnformatted($"{ActorWindow.NonHumanKind} · {name} · {owner}");
                ActorStatusDots.DrawReason(dot);
                break;
            }
            case FurnitureState item:
            {
                var dot = ActorStatusDots.ForNonHuman(connection.Objects.IsDrawn(item.ObjectId),
                    ActorStatusDots.ReportFor(connection.Objects.Unsupported, item.ObjectId), null);
                ActorStatusDots.Draw(dot, ImGui.GetTextLineHeight());
                var name = connection.Resolver.Catalog.Find(item.FurnitureIdentity).Row?.Name ?? item.FurnitureIdentity;
                ImGui.TextUnformatted($"Furnishing · {name} · {SceneOwnership.ForShared(item.CreatorId, self)}");
                ActorStatusDots.DrawReason(dot);
                break;
            }
            case LightState light:
            {
                var dot = ActorStatusDots.ForNonHuman(connection.Objects.IsDrawn(light.ObjectId),
                    ActorStatusDots.ReportFor(connection.Objects.Unsupported, light.ObjectId), null);
                ActorStatusDots.Draw(dot, ImGui.GetTextLineHeight());
                ImGui.TextUnformatted($"Light · Point light · {SceneOwnership.ForShared(light.CreatorId, self)}");
                ActorStatusDots.DrawReason(dot);
                break;
            }
            default:
                ImGui.TextDisabled(SelectionCoordinator.GoneNotice);
                break;
        }
    }

    /// <summary>
    /// TP (Codex finding 3): the Download bar while a reliable total exists
    /// (files finished, plus the current file's part while it downloads with a
    /// declared length, and the whole file once received and verifying), labelled with the download only, never Ready. Before the
    /// manifest there is no total: the stage text below stands alone, because
    /// the bundled ImGui's progress bar has no indeterminate mode.
    /// </summary>
    internal static void DrawDownload(HumanDownloadStatus download)
    {
        if (download.Fraction is { } fraction)
            ImGui.ProgressBar((float)fraction, new Vector2(-1, 0), download.BarLabel);
    }

    // ---- Placement -------------------------------------------------------

    /// <summary>
    /// ImGui's moving window being this window is the player's drag (never
    /// just an active item: every field here is one). When it ends, an
    /// offset is kept only if the window moved. True while it is dragged.
    /// </summary>
    private bool ObserveDrag(RscObjectId target)
    {
        var handle = windows.LastHandle(RscWindowTracker.ObjectControls);
        var lastRect = windows.LastRect(RscWindowTracker.ObjectControls);
        if (ImGuiWindowState.Moving(handle))
        {
            if (lastRect is { } rect)
                placement.BeginDrag(rect.Min);
            return true;
        }
        if (placement.Dragging && lastRect is { } moved)
            placement.EndDrag(moved.Min, Project(target).Screen);
        return false;
    }

    private Vector2 PlaceNow(RscObjectId target)
    {
        var (screen, ready, viewport, radius) = Project(target);
        return placement.Place(screen, ready, viewport, PlacementSize(), Held(), radius);
    }

    /// <summary>The size drawn last frame; on the first frame of an opening, the first size (scaled, as Dalamud applies it).</summary>
    private Vector2 PlacementSize() =>
        windows.LastRect(RscWindowTracker.ObjectControls) is { } rect ? rect.Size : FirstSize * ImGuiHelpers.GlobalScale;

    /// <summary>
    /// This frame's hold (Codex's candidate review, finding 1): the pointer
    /// over the rectangle shown now or ImGui's hovered window being it, an
    /// item of it active, or one of its popups open (<see cref="ObjectControlsHold"/>).
    /// </summary>
    private bool Held()
    {
        var handle = windows.LastHandle(RscWindowTracker.ObjectControls);
        if (handle == 0)
            return false;
        nint[] own = [handle];
        var gizmoDragging = connection.Gizmo.View.Phase == FurnitureGizmoPhase.Dragging ||
            connection.HumanGizmo?.View.Phase == HumanGizmoPhase.Dragging;
        return ObjectControlsHold.Held(ImGuiWindowState.Mouse(), windows.LastRect(RscWindowTracker.ObjectControls),
            ImGuiWindowState.Hovered(own), ImGuiWindowState.ItemActive(own), ImGuiWindowState.PopupOpen(own), gizmoDragging);
    }

    /// <summary>
    /// The target's projected point and the gizmo's reach around it
    /// (<see cref="GizmoScreenExtent.Radius"/>, for the widest operation RSC
    /// draws: a light, which only moves, gets the ring's clearance too), once
    /// per frame and target, with the gizmo overlay's own camera read.
    /// </summary>
    private (Vector2? Screen, bool Ready, ScreenRect Viewport, float? Radius) Project(RscObjectId target)
    {
        var frame = ImGui.GetFrameCount();
        if (frame == cameraFrame && cameraTarget == target)
            return projected;
        cameraFrame = frame;
        cameraTarget = target;
        var main = ImGui.GetMainViewport();
        var viewport = ScreenRect.Of(main.Pos, main.Size);
        if (!FurnitureGizmoOverlay.TryReadCamera(out var camera))
            return projected = (null, false, viewport, null);
        viewport = ScreenRect.Of(camera.ViewportPosition, camera.ViewportSize);
        if (TargetWorld(target) is not { } world || !GizmoCameraMath.TryProject(camera, world, out var screen))
            return projected = (null, true, viewport, null);
        return projected = (screen, true, viewport, GizmoScreenExtent.Radius(camera, world, GizmoScreenExtent.AnyOperation));
    }

    /// <summary>Where the target is: a drag's preview while it is dragged, else its desired position (a human not drawn yet included).</summary>
    private Vector3? TargetWorld(RscObjectId target)
    {
        if (selection.SelectedIsHuman)
        {
            if (connection.HumanGizmo?.View is { Phase: HumanGizmoPhase.Dragging, HandlePosition: { } handle })
                return handle;
            return connection.Runtime.HumanActors.Read().Humans.FirstOrDefault(human => human.ObjectId == target) is { } shared
                ? new Vector3(shared.Position.X, shared.Position.Y, shared.Position.Z)
                : null;
        }
        var view = connection.Gizmo.View;
        if (view.Busy == target && view.PreviewPosition is { } preview)
            return preview;
        return StateOf(target) switch
        {
            LightState light => LightLocalObjectHost.PositionOf(light),
            ActorState actor => FurnitureLocalObjectHost.ToVector(actor.Position),
            FurnitureState item => FurnitureLocalObjectHost.ToVector(item.Position),
            _ => null,
        };
    }

    private AuthoritativeObjectState? StateOf(RscObjectId target) => connection.Runtime.DesiredLocalObjects()
        .FirstOrDefault(state => state.ObjectId == target && state is FurnitureState or LightState or ActorState);
}

/// <summary>OC (design r2, 3.4): what a tab draws instead of the selected object's editor.</summary>
internal static class ObjectControlsPlaceholder
{
    internal const string EditingText = "Editing in Object controls";
    internal const string BringToFrontLabel = "Bring to front";

    /// <summary>
    /// With an object selected, "Editing in Object controls" and Bring to
    /// front, and true (the tab draws no editor). Otherwise the here rule's
    /// notice, if any, and false.
    /// </summary>
    internal static bool Draw(SelectionCoordinator selection)
    {
        if (selection.Selected is null)
        {
            if (selection.Notice is { } notice)
                ImGui.TextDisabled(notice);
            return false;
        }
        ImGui.TextDisabled(EditingText);
        ImGui.SameLine();
        if (ImGui.SmallButton(BringToFrontLabel + "##rsc-object-controls-front"))
            selection.BringToFront();
        return true;
    }
}
