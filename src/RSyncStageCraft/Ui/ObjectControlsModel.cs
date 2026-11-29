using System.Numerics;
using RSyncStageCraft.Core.Protocol;

namespace RSyncStageCraft.Ui;

/// <summary>OC: a screen rectangle in ImGui's absolute coordinates.</summary>
internal readonly record struct ScreenRect(Vector2 Min, Vector2 Max)
{
    internal static ScreenRect Of(Vector2 position, Vector2 size) => new(position, position + size);

    internal Vector2 Size => Max - Min;

    internal Vector2 Center => (Min + Max) / 2;

    internal bool Contains(Vector2 point) => point.X >= Min.X && point.X <= Max.X && point.Y >= Min.Y && point.Y <= Max.Y;

    internal ScreenRect Expand(float margin) => new(Min - new Vector2(margin), Max + new Vector2(margin));

    internal Vector2 ClampPoint(Vector2 point) => Vector2.Clamp(point, Min, Max);
}

/// <summary>
/// OC (design r2, 3.3): where Object controls is placed each frame, as plain
/// values. Beside its target's projected screen point and outside the
/// gizmo's screen area (its reach from the target, measured with ImGuizmo's
/// own projection by <see cref="GizmoScreenExtent"/>, plus a margin), clamped to
/// the viewport; at the nearest viewport edge when the target is off screen
/// or behind the camera (<see cref="OffScreen"/>); where it was when the
/// camera is unavailable. It holds its last position while it is hovered, one
/// of its items is active or one of its popups is open, so the rectangle the
/// player sees and clicks is the one it is at. A drag of the window by the
/// player keeps the new offset from the target, only when the drag actually
/// moved it, until the target changes.
/// </summary>
internal sealed class ObjectControlsPlacement
{
    /// <summary>Space kept between the gizmo's area and the window.</summary>
    internal const float Margin = 24f;

    /// <summary>A window that ends a drag within this distance of where it started was only clicked.</summary>
    internal const float ClickTolerance = 0.5f;

    private RscObjectId? target;
    private Vector2? offset;
    private Vector2? last;
    private Vector2? dragStart;

    /// <summary>The position used last, if any.</summary>
    internal Vector2? Last => last;

    /// <summary>The player's own offset from the target, kept until the target changes.</summary>
    internal Vector2? Offset => offset;

    /// <summary>True while the target is behind the camera or outside the viewport.</summary>
    internal bool OffScreen { get; private set; }

    /// <summary>True while the player drags the window.</summary>
    internal bool Dragging => dragStart is not null;

    internal RscObjectId? TargetId => target;

    /// <summary>A new target resets the player's offset; the same target keeps it.</summary>
    internal void Follow(RscObjectId? objectId)
    {
        if (objectId == target)
            return;
        target = objectId;
        offset = null;
        dragStart = null;
        OffScreen = false;
    }

    /// <summary>
    /// The gizmo's reach plus the margin. <paramref name="gizmoRadius"/> is
    /// the reach measured for this frame's camera and target
    /// (<see cref="GizmoScreenExtent.Radius"/>); without one, the reach of
    /// the widest gizmo RSC draws, facing the camera, at the viewport's width
    /// (ImGuizmo's default size scales with the width, not the height).
    /// </summary>
    internal static float Clearance(ScreenRect viewport, float? gizmoRadius = null) =>
        (gizmoRadius is { } radius && float.IsFinite(radius) && radius > 0
            ? radius
            : GizmoScreenExtent.Fallback(viewport.Size.X, GizmoScreenExtent.AnyOperation)) + Margin;

    /// <summary>
    /// This frame's position. <paramref name="targetScreen"/> is the target's
    /// projected point (null when it is behind the camera or cannot be
    /// projected); <paramref name="held"/> is true while the window is
    /// hovered, one of its items is active or one of its popups is open;
    /// <paramref name="gizmoRadius"/> is the gizmo's measured reach, if any.
    /// </summary>
    internal Vector2 Place(Vector2? targetScreen, bool cameraReady, ScreenRect viewport, Vector2 size, bool held,
        float? gizmoRadius = null)
    {
        if (held && last is { } kept)
            return kept;
        if (!cameraReady)
            return last ??= Clamp(viewport.Center - size / 2, viewport, size);

        Vector2 position;
        if (targetScreen is { } point && viewport.Contains(point))
        {
            OffScreen = false;
            position = offset is { } own ? point + own : Beside(point, viewport, size, gizmoRadius);
        }
        else
        {
            OffScreen = true;
            position = targetScreen is { } outside
                ? Beside(viewport.ClampPoint(outside), viewport, size, gizmoRadius)
                : NearestEdge(last ?? new Vector2(viewport.Max.X, viewport.Center.Y - size.Y / 2), viewport, size);
        }
        position = Clamp(position, viewport, size);
        last = position;
        return position;
    }

    /// <summary>Right of the gizmo's area, or left of it when the right does not fit; vertically centred on the target.</summary>
    internal static Vector2 Beside(Vector2 point, ScreenRect viewport, Vector2 size, float? gizmoRadius = null)
    {
        var clearance = Clearance(viewport, gizmoRadius);
        var x = point.X + clearance;
        if (x + size.X > viewport.Max.X)
            x = point.X - clearance - size.X;
        return new Vector2(x, point.Y - size.Y / 2);
    }

    /// <summary>Moves a window to the viewport edge it is nearest to (an off-screen target behind the camera).</summary>
    internal static Vector2 NearestEdge(Vector2 position, ScreenRect viewport, Vector2 size)
    {
        var clamped = Clamp(position, viewport, size);
        var left = clamped.X - viewport.Min.X;
        var right = viewport.Max.X - (clamped.X + size.X);
        var top = clamped.Y - viewport.Min.Y;
        var bottom = viewport.Max.Y - (clamped.Y + size.Y);
        var nearest = MathF.Min(MathF.Min(left, right), MathF.Min(top, bottom));
        if (nearest == left)
            return clamped with { X = viewport.Min.X };
        if (nearest == right)
            return clamped with { X = viewport.Max.X - size.X };
        return nearest == top ? clamped with { Y = viewport.Min.Y } : clamped with { Y = viewport.Max.Y - size.Y };
    }

    /// <summary>Keeps the whole window inside the viewport (its top-left corner when it is larger).</summary>
    internal static Vector2 Clamp(Vector2 position, ScreenRect viewport, Vector2 size)
    {
        var max = Vector2.Max(viewport.Min, viewport.Max - size);
        return Vector2.Clamp(position, viewport.Min, max);
    }

    /// <summary>ImGui's moving window became Object controls: the drag starts where the window is.</summary>
    internal void BeginDrag(Vector2 windowPosition) => dragStart ??= windowPosition;

    /// <summary>
    /// The drag ended. An offset from the target is recorded only when the
    /// window actually moved (a plain click on its title or background also
    /// sets ImGui's moving window) and the target is on screen.
    /// </summary>
    internal void EndDrag(Vector2 windowPosition, Vector2? targetScreen)
    {
        if (dragStart is not { } start)
            return;
        dragStart = null;
        if (Vector2.Distance(start, windowPosition) <= ClickTolerance)
            return;
        last = windowPosition;
        if (!OffScreen && targetScreen is { } point)
            offset = windowPosition - point;
    }
}

/// <summary>
/// OC (Codex's candidate review, finding 1): whether Object controls holds
/// its position this frame, from this frame's observations only: the pointer
/// over the rectangle the player sees now (last frame's, with the claim's
/// margin) or ImGui's hovered window being it (computed this frame), one of
/// its items active, or one of its popups open. Dalamud's <c>IsHovered</c> is
/// last frame's and is not used: a pointer that enters while the target or
/// the camera moves would otherwise see the window move away under its click.
/// While an RSC gizmo drag is in progress the pointer over the rectangle does
/// not hold it: the pointer is the gizmo's, the window keeps following the
/// dragged object (ImGui's hovered window is cleared for a press it does not
/// own, so the other terms stay false), and it never freezes over the gizmo.
/// </summary>
internal static class ObjectControlsHold
{
    internal static bool Held(Vector2 mouse, ScreenRect? shown, bool hoveredNow, bool itemActive, bool popupOpen, bool gizmoDragging) =>
        hoveredNow || itemActive || popupOpen ||
        (!gizmoDragging && shown is { } rect && rect.Expand(GizmoInputClaim.Margin).Contains(mouse));
}

/// <summary>
/// OC (design r2, 3.3, Codex finding 1): one frame's inputs to the input
/// claim, read before the overlays. Every rectangle is from RSC's own
/// windows in the <c>WindowSystem</c>; the full-viewport gizmo overlays and
/// the loading indicator are plain <c>ImGui.Begin</c> calls and never part of
/// it.
/// </summary>
internal readonly record struct GizmoClaimInputs(
    bool Pressed,
    Vector2 Mouse,
    bool HoveredRscWindow,
    bool RscItemActive,
    bool RscPopupOpen,
    bool RscWindowFirstFrame,
    ScreenRect? ObjectControlsNow,
    ScreenRect? ObjectControlsLast,
    IReadOnlyList<ScreenRect> OtherWindowsLast);

/// <summary>
/// OC (design r2, 3.3, items 2 to 4): whether this frame's left press is
/// claimed by RSC's windows, and whether an overlay skips its gizmo call for
/// it. A claimed press while the overlay is idle skips every ImGuizmo call
/// that frame, so no RSC drag starts from it; nothing native is ever
/// disabled. A drag already in progress is never skipped: it runs until
/// release or one of the overlays' existing end paths.
/// </summary>
internal static class GizmoInputClaim
{
    /// <summary>The margin around Object controls' rectangles (a growing or moving window is covered).</summary>
    internal const float Margin = 12f;

    internal static bool Claimed(in GizmoClaimInputs inputs)
    {
        if (!inputs.Pressed)
            return false;
        // The whole viewport: an RSC popup open (the click that closes it lands while it is open), or an RSC
        // window that is open now and was not drawn last frame.
        if (inputs.RscPopupOpen || inputs.RscWindowFirstFrame || inputs.HoveredRscWindow || inputs.RscItemActive)
            return true;
        if (inputs.ObjectControlsNow is { } now && now.Expand(Margin).Contains(inputs.Mouse))
            return true;
        if (inputs.ObjectControlsLast is { } before && before.Expand(Margin).Contains(inputs.Mouse))
            return true;
        foreach (var window in inputs.OtherWindowsLast)
        {
            if (window.Contains(inputs.Mouse))
                return true;
        }
        return false;
    }

    /// <summary>The frames of an opening during which a window not drawn yet claims the whole viewport.</summary>
    internal const int OpeningFrames = 2;

    /// <summary>
    /// Whether an RSC window that has been open for <paramref name="openFrames"/>
    /// frames (this one included) and was not drawn last frame is opening:
    /// it may appear this frame. A window that stays undrawn (collapsed) stops
    /// claiming after the opening frames.
    /// </summary>
    internal static bool Opening(int openFrames, bool drawnLast) => openFrames is > 0 and <= OpeningFrames && !drawnLast;

    /// <summary>The overlay's decision: skip RSC's gizmo call only on a claimed press while it is not dragging.</summary>
    internal static bool SkipGizmo(bool claimedPress, bool dragging) => claimedPress && !dragging;
}

/// <summary>
/// OC: the rectangles and ImGui window handles RSC's <c>WindowSystem</c>
/// windows were drawn with, kept for the next frame's claim and placement.
/// Each window records itself from its own <c>Draw</c>. Codex's candidate
/// review, finding 2: Dalamud skips <c>Draw</c> for a collapsed window, so
/// after the windows the plugin also records each window ImGui began this
/// frame and that did not record itself (<see cref="ObserveBegun"/>): a
/// collapsed window is kept as its title bar, never as the whole viewport.
/// </summary>
internal sealed class RscWindowTracker
{
    internal const string Main = "main";
    internal const string ObjectControls = "object-controls";

    private Dictionary<string, (nint Handle, ScreenRect Rect)> current = new(StringComparer.Ordinal);
    private Dictionary<string, (nint Handle, ScreenRect Rect)> last = new(StringComparer.Ordinal);

    /// <summary>At the start of the plugin's draw: this frame's records start empty, the last frame's are kept.</summary>
    internal void BeginFrame()
    {
        (last, current) = (current, last);
        current.Clear();
    }

    internal void Record(string window, nint handle, Vector2 position, Vector2 size) =>
        current[window] = (handle, ScreenRect.Of(position, size));

    /// <summary>Whether the window recorded itself this frame (from its <c>Draw</c>).</summary>
    internal bool RecordedNow(string window) => current.ContainsKey(window);

    /// <summary>
    /// After the windows were drawn: a window ImGui began this frame
    /// (<paramref name="begun"/>: its handle, position and current size, which
    /// for a collapsed window is its title bar) is recorded if its <c>Draw</c>
    /// did not run. A window that recorded itself, or was not begun, is left as it is.
    /// </summary>
    internal void ObserveBegun(string window, (nint Handle, Vector2 Position, Vector2 Size)? begun)
    {
        if (begun is not { } seen || seen.Handle == 0 || RecordedNow(window))
            return;
        Record(window, seen.Handle, seen.Position, seen.Size);
    }

    internal bool DrawnLast(string window) => last.ContainsKey(window);

    internal ScreenRect? LastRect(string window) => last.TryGetValue(window, out var record) ? record.Rect : null;

    internal nint LastHandle(string window) => last.TryGetValue(window, out var record) ? record.Handle : 0;

    /// <summary>The handles of every RSC window drawn last frame.</summary>
    internal IReadOnlyCollection<nint> LastHandles => last.Values.Select(record => record.Handle).Where(handle => handle != 0).ToArray();

    /// <summary>The last-frame rectangles of every RSC window except <paramref name="window"/>.</summary>
    internal IReadOnlyList<ScreenRect> LastRectsExcept(string window) =>
        last.Where(pair => pair.Key != window).Select(pair => pair.Value.Rect).ToArray();
}

/// <summary>
/// OC (design r2, section 4): a five-row list scrolls the selected row into
/// view once when the selection changed from elsewhere (with the clipper the
/// row may not be drawn).
/// </summary>
internal sealed class ListFollow
{
    private int seen = -1;

    /// <summary>
    /// The scroll that brings row <paramref name="index"/> into view, once per
    /// selection change, or null when nothing is due (no change, the row is
    /// not in this list, or it is already fully visible).
    /// </summary>
    internal float? Due(int changes, int index, float pitch, float scrollY, float visibleHeight)
    {
        if (changes == seen)
            return null;
        if (index < 0)
        {
            seen = changes;
            return null;
        }
        seen = changes;
        return Into(index, pitch, scrollY, visibleHeight);
    }

    internal static float? Into(int index, float pitch, float scrollY, float visibleHeight)
    {
        var top = index * pitch;
        var bottom = top + pitch;
        return top >= scrollY && bottom <= scrollY + visibleHeight ? null : top;
    }
}
