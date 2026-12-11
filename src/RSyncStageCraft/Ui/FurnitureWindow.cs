using System.Numerics;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface.Utility.Raii;
using RSyncStageCraft.Adapters;
using RSyncStageCraft.Core.Connection;
using RSyncStageCraft.Core.Furniture;
using RSyncStageCraft.Core.Lights;
using RSyncStageCraft.Core.Protocol;

namespace RSyncStageCraft.Ui;

/// <summary>
/// The Furniture &amp; lights tab of the main window (a window of its
/// own before, hence the name). Browse the furniture catalogue, place items
/// and point lights, and edit the shared furniture and lights at the
/// player's current place. Every change goes to the server; what is drawn
/// comes back from the server, for this player exactly as for everyone else.
/// Lists are virtualized: only visible rows and their icons are drawn. The
/// main window draws the connection and location banner, clears the
/// selection on a change of tab, and lists what is not drawn in Scene here.
/// UI 2: the placed furniture and lights and the selected one's properties
/// come first, then Place light, then the catalogue (search, filters,
/// results and Place where I stand) under an initially collapsed Catalogue
/// header.
/// UI 3: Place where I stand sits under the catalogue search, above the
/// results; the selected item's or light's Move to me and Delete come right
/// under its heading, above the gizmo; Delete asks for Confirm delete (reset
/// by any selection or scene change, or the target leaving, as for actors);
/// one Show gizmo toggle replaces the mode radios; Facing is a value bar with
/// an exact typed value. The editing permissions and commands are unchanged.
/// Candidate S: Place where I stand is Place Furniture; Place light moved
/// into the (still collapsible, initially collapsed) Catalogue, right of
/// Place Furniture, with the selected furnishing beside them; then search
/// and filters, then the count and results. A light's Brightness and Range
/// are value bars with an exact typed value, like Facing. Their behaviour,
/// gates, limits and validation are unchanged.
/// OC (design r2): the selected item's or light's editor is drawn only by
/// Object controls, through <see cref="DrawSelectedHere"/>; while an object
/// is selected this tab shows "Editing in Object controls" under its list. A
/// row selects through the <see cref="SelectionCoordinator"/>, which also
/// drops a selection that is no longer here. The list shows five rows and
/// scrolls beyond them.
/// </summary>
internal sealed class FurnitureWindow
{
    private const float CatalogueRow = 40f;
    private const float PlacedRow = 28f;
    private const float PropertiesIcon = 56f;
    private static readonly Vector4 Good = new(0.45f, 0.85f, 0.45f, 1f);
    private static readonly Vector4 Waiting = new(0.95f, 0.8f, 0.35f, 1f);
    private static readonly Vector4 Bad = new(0.95f, 0.45f, 0.4f, 1f);

    private readonly PluginConnection connection;
    private readonly FurnitureIcons icons;
    private readonly Func<ClientPlace?> location;
    private readonly Func<PlayerPose?> pose;
    private readonly FurnitureCatalogBrowser browser;
    private string search = string.Empty;
    private FurnitureSourceFilter sourceFilter = FurnitureSourceFilter.All;
    private FurnitureSupport? selectedSupport;
    private readonly FurnitureTransformDraft draft = new();
    private readonly LightDraft lightDraft = new();
    private readonly ActorDeleteConfirmation deletion = new();
    // UI 3 r1: apply-on-release for the selected item's or light's fields (one edit at a time).
    private readonly EditCommitSession edits = new();
    private string? draftMessage;
    private volatile string? message;
    private int pending;
    // OC: the one selection, and the list's scroll to a selection made elsewhere.
    private readonly SelectionCoordinator selection;
    private readonly ListFollow follow = new();

    internal FurnitureWindow(
        PluginConnection connection,
        FurnitureIcons icons,
        Func<ClientPlace?> location,
        Func<PlayerPose?> pose,
        SelectionCoordinator selection)
    {
        this.connection = connection;
        this.icons = icons;
        this.location = location;
        this.pose = pose;
        this.selection = selection;
        browser = new FurnitureCatalogBrowser(connection.Resolver.Catalog);
    }

    /// <summary>Draws the tab's content. The main window handles scrolling over scrub fields.</summary>
    internal void Draw()
    {
        var connected = connection.Service.Status.IsConnected;
        var here = location()?.Scene;
        DrawMessages();

        ImGui.Spacing();
        ImGui.Separator();
        DrawPlaced(here);
        ImGui.Spacing();
        ImGui.Separator();
        // Initially collapsed (ImGui keeps it open or closed for the session once toggled).
        if (ImGui.CollapsingHeader("Catalogue##furniture-catalogue"))
            DrawCatalogue(connected, here);
        DrawNotDrawnLink();
    }

    /// <summary>
    /// OC (design r2, 3.4): the selected furniture item's or light's editor at
    /// this place, drawn by Object controls only. False when none here is selected.
    /// </summary>
    internal bool DrawSelectedHere()
    {
        if (location()?.Scene is not { } place || connection.Gizmo.View.Selected is not { } chosen)
            return false;
        var selected = connection.Runtime.DesiredLocalObjects()
            .FirstOrDefault(state => state is FurnitureState or LightState && state.Location == place && state.ObjectId == chosen);
        if (selected is null)
            return false;
        var connected = connection.Service.Status.IsConnected;
        DrawMessages();
        if (selected is LightState light)
            DrawLightProperties(connected, light, connection.Gizmo.View, pose());
        else
            DrawProperties(connected, (FurnitureState)selected, connection.Gizmo.View, pose());
        return true;
    }

    /// <summary>
    /// UI 3: every frame from the plugin's draw, whether or not an editor is
    /// drawn: a selection or scene change, or an armed item or light that is
    /// no longer in this scene's desired objects, disarms Confirm delete.
    /// </summary>
    internal void ObserveSelection()
    {
        var scene = location()?.Scene;
        var selected = connection.Gizmo.View.Selected;
        // OC: a session or account change also disarms, even while the object is still desired.
        deletion.ObserveSelection(selected, scene, deletion.Armed is null || PlacedHere(selected, scene), connection.Service.SessionSerial);
        // UI 3 r1: before any commit, even while the editor is hidden: a selection, scene, connection,
        // session or history change, or a newer revision of the item, cancels an open field edit.
        // UI 3 r2: every frame, so an edit whose editor was not drawn (another tab, closed, locked) is discarded too.
        if (edits.Observe(EditControls.ContextOf(connection, SelectedHere(selected, scene), scene)))
            ResetDrafts();
    }

    /// <summary>UI 3 r1: unload drops an unfinished field edit; nothing is sent.</summary>
    internal void DiscardEdits()
    {
        edits.Close();
        ResetDrafts();
    }

    private void ResetDrafts()
    {
        draft.Reset();
        lightDraft.Reset();
    }

    /// <summary>UI 3 r1: the selected desired furniture item or light of this scene, if any.</summary>
    private AuthoritativeObjectState? SelectedHere(RscObjectId? objectId, SceneLocation? scene) =>
        objectId is { } id && scene is { } place
            ? connection.Runtime.DesiredLocalObjects().FirstOrDefault(state =>
                state is FurnitureState or LightState && state.ObjectId == id && state.Location == place)
            : null;

    /// <summary>UI 3: whether this id is a desired furniture item or light of this scene (the same snapshot the list reads).</summary>
    private bool PlacedHere(RscObjectId? objectId, SceneLocation? scene) =>
        objectId is { } id && scene is { } place &&
        connection.Runtime.DesiredLocalObjects().Any(state => state is FurnitureState or LightState && state.ObjectId == id && state.Location == place);

    private void DrawMessages()
    {
        if (Volatile.Read(ref pending) > 0)
            ImGui.TextDisabled("Sending...");
        if (message is { } text)
            ImGui.TextWrapped(text);
    }

    // ---- Catalogue -------------------------------------------------------

    private void DrawCatalogue(bool connected, SceneLocation? here)
    {
        // Candidate S: the two place buttons and the selected furnishing first, then search and filters, then the count and results.
        DrawCatalogueSelection(connected, here);
        ImGui.Spacing();
        ImGui.SetNextItemWidth(240);
        ImGui.InputTextWithHint("##furniture-search", "Filter by name (optional)", ref search, 64);
        ImGui.SameLine();
        SourceRadio("All", FurnitureSourceFilter.All);
        ImGui.SameLine();
        SourceRadio("Indoor", FurnitureSourceFilter.Indoor);
        ImGui.SameLine();
        SourceRadio("Outdoor", FurnitureSourceFilter.Outdoor);
        // Recomputed only when a filter changed, not every frame.
        browser.SetFilter(search, sourceFilter);

        ImGui.Spacing();
        var rows = browser.Rows;
        ImGui.TextDisabled(rows.Count == 1 ? "1 item" : $"{rows.Count} items");
        using (var list = ImRaii.Child("##furniture-catalogue", new Vector2(-1, 220), true))
        {
            if (list.Success)
            {
                VirtualList.Draw(rows.Count, CatalogueRow, index =>
                {
                    var row = rows[index];
                    if (RowSelectable(row.Identity, browser.Selected == row, CatalogueRow, row.IconId,
                            row.Name, SourceName(row.Source)))
                        SelectCatalogue(row);
                });
            }
        }
    }

    private void SourceRadio(string label, FurnitureSourceFilter value)
    {
        if (ImGui.RadioButton(label, sourceFilter == value))
            sourceFilter = value;
    }

    private void SelectCatalogue(FurnitureCatalogRow row)
    {
        if (!browser.Select(row))
            return;
        // Checks the item's layout on disk once; cached afterwards.
        selectedSupport = connection.Resolver.Resolve(row.Identity);
    }

    private void DrawCatalogueSelection(bool connected, SceneLocation? here)
    {
        // Candidate S: Place Furniture, then Place light right of it (independent of the selection), then the selected furnishing.
        var selected = browser.Selected;
        var support = selected is null ? null : selectedSupport;
        var blocked = selected is null || support is null
            ? "Select an item below to place it."
            : PlaceBlock.Reason(connected, here is not null && pose() is not null,
                support.IsSupported ? null : support.Describe(), connection.Gizmo.View.CanEdit);
        using (ImRaii.Disabled(blocked is not null))
        {
            if (ImGui.Button("Place Furniture") && selected is not null)
            {
                var player = pose()!;
                Send(connection.Editor.PlaceAsync(here, selected.Identity, player.Position, player.Rotation),
                    $"Placed {selected.Name}.");
            }
        }
        if (blocked is not null && ImGui.IsItemHovered(ImGuiHoveredFlags.AllowWhenDisabled))
            ImGui.SetTooltip(blocked);
        ImGui.SameLine();
        DrawPlaceLight(connected, here);

        if (selected is null || support is null)
        {
            ImGui.TextDisabled("Selected: none. Select an item below to place it.");
            return;
        }
        icons.Draw(selected.IconId, PropertiesIcon);
        ImGui.SameLine();
        using (ImRaii.Group())
        {
            ImGui.TextUnformatted($"Selected: {selected.Name}");
            ImGui.TextDisabled($"{SourceName(selected.Source)}, shared as {selected.Identity}");
            ImGui.TextColored(support.IsSupported ? Good : Bad, support.Describe());
            if (support.Layout is { } layout)
                ImGui.TextDisabled($"Layout: {layout}");
        }
        if (!support.IsSupported)
            ImGui.TextDisabled("Only single-model items can be shared in this version.");
    }

    /// <summary>
    /// Places one point light at the player's position with the
    /// defaults: white, brightness 1, range 8 yalms.
    /// </summary>
    private void DrawPlaceLight(bool connected, SceneLocation? here)
    {
        var blocked = PlaceBlock.Reason(connected, here is not null && pose() is not null, null,
            connection.Gizmo.View.CanEdit);
        using (ImRaii.Disabled(blocked is not null))
        {
            if (ImGui.Button("Place light"))
                Send(connection.Editor.PlaceLightAsync(here, pose()!.Position), "Placed a light.");
        }
        if (ImGui.IsItemHovered(ImGuiHoveredFlags.AllowWhenDisabled))
            ImGui.SetTooltip(blocked ??
                $"A white point light where you stand (brightness {LightLimits.DefaultIntensity:0.##}, range {LightLimits.DefaultRange:0.##} yalms).");
    }

    // ---- Placed furniture and lights, and properties ---------------------

    private void DrawPlaced(SceneLocation? here)
    {
        ImGui.TextUnformatted("Furniture and lights here");
        if (here is not { } place)
        {
            ImGui.TextDisabled("Unknown location.");
            return;
        }

        var placed = connection.Runtime.DesiredLocalObjects()
            .Where(state => state is FurnitureState or LightState && state.Location == place)
            .OrderBy(state => state is LightState ? 1 : 0)
            .ThenBy(state => state.ObjectId.Value)
            .ToArray();
        var lights = placed.Count(state => state is LightState);
        ImGui.TextDisabled(
            $"{placed.Length - lights} item(s), {lights} light(s); {connection.Objects.OwnedCount} drawn on this client.");
        // OC: a selection that is no longer here is dropped by the coordinator every frame, for every kind.
        if (placed.Length == 0)
        {
            ObjectControlsPlaceholder.Draw(selection);
            return;
        }

        var player = pose();
        // OC (section 4): five rows, scrolling beyond five, virtualized.
        var pitch = PlacedRow + ImGui.GetStyle().ItemSpacing.Y;
        var height = Math.Min(placed.Length, ActorWindow.VisibleRows) * pitch + ImGui.GetStyle().WindowPadding.Y * 2;
        using (var list = ImRaii.Child("##furniture-placed", new Vector2(-1, height), true))
        {
            if (list.Success)
            {
                var chosen = selection.Selected;
                var at = chosen is { } target ? Array.FindIndex(placed, state => state.ObjectId == target) : -1;
                if (follow.Due(selection.Changes, at, pitch, ImGui.GetScrollY(), height - ImGui.GetStyle().WindowPadding.Y * 2) is { } scroll)
                    ImGui.SetScrollY(scroll);
                VirtualList.Draw(placed.Length, PlacedRow, index =>
                {
                    var isSelected = chosen == placed[index].ObjectId;
                    if (placed[index] is LightState light)
                    {
                        var lightDetail = player is null
                            ? $"range {light.Range:0.##} y"
                            : $"{Vector3.Distance(player.Position, LightLocalObjectHost.PositionOf(light)):0.0} y away";
                        if (RowSelectable(light.ObjectId.Value.ToString("N"), isSelected, PlacedRow, 0,
                                "Point light", lightDetail, isLight: true))
                            selection.Select(isSelected ? null : light.ObjectId);
                        return;
                    }
                    var furniture = (FurnitureState)placed[index];
                    var row = connection.Resolver.Catalog.Find(furniture.FurnitureIdentity).Row;
                    var detail = player is null
                        ? $"facing {FurnitureEditor.YawDegrees(furniture.Rotation):0} deg"
                        : $"{Vector3.Distance(player.Position, PositionOf(furniture)):0.0} y away";
                    if (RowSelectable(furniture.ObjectId.Value.ToString("N"), isSelected, PlacedRow,
                            row?.IconId ?? 0, row?.Name ?? furniture.FurnitureIdentity, detail))
                        selection.Select(isSelected ? null : furniture.ObjectId);
                });
            }
        }

        ImGui.Spacing();
        // OC (3.4): the selected item's or light's editor is in Object controls.
        if (!ObjectControlsPlaceholder.Draw(selection))
            ImGui.TextDisabled("Select an item or light above to edit it.");
    }

    /// <summary>
    /// The selected placed item: its icon and name, the gizmo, the typed
    /// transform, move to me and delete. The X, Y, Z and Facing fields are one
    /// draft (<see cref="FurnitureTransformDraft"/>): typing sends and draws
    /// nothing until the edit is finished (UI 3 r1), then exactly one
    /// transform update is sent from the shown revision through the gizmo's
    /// commit path; Esc or a selection or scene change cancels it. While a drag or any furniture update is in progress no
    /// edit is offered: the item's shown revision is about to change.
    /// </summary>
    private void DrawProperties(bool connected, FurnitureState furniture, FurnitureGizmoView gizmo, PlayerPose? player)
    {
        var row = connection.Resolver.Catalog.Find(furniture.FurnitureIdentity).Row;
        var name = row?.Name ?? furniture.FurnitureIdentity;

        ImGui.TextUnformatted("Furniture properties");
        icons.Draw(row?.IconId ?? 0, PropertiesIcon);
        ImGui.SameLine();
        using (ImRaii.Group())
        {
            ImGui.TextUnformatted(name);
            ImGui.TextDisabled(row is null ? furniture.FurnitureIdentity : $"{SourceName(row.Source)}, {row.Identity}");
        }

        using var id = ImRaii.PushId(furniture.ObjectId.Value.ToString("N"));
        var locked = !connected || !gizmo.CanEdit || Volatile.Read(ref pending) > 0;
        if (draft.ObjectId != furniture.ObjectId)
            draftMessage = null;
        draft.Sync(furniture, locked);

        // UI 3: Move to me and Delete under the heading, above the gizmo (the same commands and permissions).
        // UI 3 r1: Undo and Redo join them; Move to me now takes the gizmo's apply path (one edit).
        var scene = location()?.Scene;
        using (ImRaii.Disabled(locked))
        {
            if (player is not null)
            {
                if (ImGui.Button("Move to me"))
                {
                    DiscardEdits();
                    if (!connection.Gizmo.ApplyTransform(furniture, player.Position,
                            FurnitureLocalObjectHost.ToQuaternion(furniture.Rotation)))
                        draftMessage = "Another change is in progress; not moved.";
                }
                ImGui.SameLine();
            }
            if (deletion.Draw(furniture.ObjectId, scene))
            {
                DiscardEdits();
                Send(connection.Editor.DeleteAsync(furniture), $"Deleted {name}.");
            }
        }
        EditControls.DrawHistory(connection, furniture, locked, DiscardEdits, (target, origin) =>
            connection.Gizmo.ApplyTransform(furniture, target.Position, target.Rotation, origin));
        EditControls.DrawNotice(connection, furniture.ObjectId);

        DrawGizmoControls(gizmo, canRotate: true);
        using var disabled = ImRaii.Disabled(locked);

        // Scrubbing, scrolling or typing changes only the local draft until the edit is finished.
        float x = draft.X, y = draft.Y, z = draft.Z, facing = draft.Facing;
        EditControls.BeginFields();
        ImGui.TextUnformatted("Position");
        ScrubControls.Position("position", ref x, ref y, ref z, MathF.Min(ImGui.GetContentRegionAvail().X, 330f));
        ImGui.TextUnformatted("Facing (degrees)");
        ScrubControls.FacingBar("transform", ref facing, MathF.Min(ImGui.GetContentRegionAvail().X, 330f));
        if (!locked)
        {
            // UI 3 r2: only the edited field's own change goes into the draft; its own completion commits it.
            var step = StepEdit(furniture, scene, EditControls.EndFields());
            if (step.ApplyChange)
                draft.Edit(x, y, z, facing);
            if (step.Decision == EditDecision.Commit)
                CommitDraft();
        }
        ImGui.TextDisabled(EditControls.EditHint);
        if (draftMessage is { } note)
            ImGui.TextColored(Waiting, note);

        DrawDye(furniture, row);
    }

    /// <summary>
    /// UI 3 r1 and r2: after the fields were drawn: cancellation first
    /// (context, then Escape), then the edited field's completion. The caller
    /// puts the change in its draft only when it belongs to the edit, then
    /// makes the one apply call on Commit.
    /// </summary>
    private EditStep StepEdit(AuthoritativeObjectState state, SceneLocation? scene, EditSignals signals)
    {
        if (EditControls.ContextOf(connection, state, scene) is not { } context)
        {
            if (edits.IsOpen)
                DiscardEdits();
            return EditStep.Nothing;
        }
        var step = edits.Step(context, signals);
        if (step.Decision == EditDecision.Discard)
        {
            ResetDrafts();
            draftMessage = null;
        }
        return step;
    }

    /// <summary>
    /// The selected light: the gizmo (Move only), and position, colour,
    /// brightness and range as one draft (<see cref="LightDraft"/>). A
    /// finished edit (UI 3 r1) sends exactly one light update from the shown
    /// revision and locks all editing until the server's event, like a dye
    /// change. Move to me, Delete, Undo and Redo as for furniture.
    /// </summary>
    private void DrawLightProperties(bool connected, LightState light, FurnitureGizmoView gizmo, PlayerPose? player)
    {
        ImGui.TextUnformatted("Light properties");
        FurnitureIcons.DrawLight(PropertiesIcon);
        ImGui.SameLine();
        using (ImRaii.Group())
        {
            ImGui.TextUnformatted("Point light");
            ImGui.TextDisabled($"Shared as {LightIdentity.Point}");
        }

        using var id = ImRaii.PushId(light.ObjectId.Value.ToString("N"));
        var locked = !connected || !gizmo.CanEdit || Volatile.Read(ref pending) > 0;
        if (lightDraft.ObjectId != light.ObjectId)
            draftMessage = null;
        lightDraft.Sync(light, locked);

        // UI 3: Move to me and Delete under the heading, above the gizmo (the same commands and permissions).
        // UI 3 r1: Undo and Redo (position only) join them; Move to me now takes the gizmo's apply path.
        var scene = location()?.Scene;
        using (ImRaii.Disabled(locked))
        {
            if (player is not null)
            {
                if (ImGui.Button("Move to me"))
                {
                    DiscardEdits();
                    if (!connection.Gizmo.ApplyLight(light, PositionPatch(player.Position)))
                        draftMessage = "Another change is in progress; not moved.";
                }
                ImGui.SameLine();
            }
            if (deletion.Draw(light.ObjectId, scene))
            {
                DiscardEdits();
                Send(connection.Editor.DeleteAsync(light), "Deleted the light.");
            }
        }
        // A light's Undo sends its position only: its colour, brightness and range are kept.
        EditControls.DrawHistory(connection, light, locked, DiscardEdits, (target, origin) =>
            connection.Gizmo.ApplyLight(light, PositionPatch(target.Position), origin));
        EditControls.DrawNotice(connection, light.ObjectId);

        DrawGizmoControls(gizmo, canRotate: false);
        using var disabled = ImRaii.Disabled(locked);

        // Scrubbing, scrolling, picking or typing changes only the local draft.
        var draftPosition = lightDraft.Position;
        float x = draftPosition.X, y = draftPosition.Y, z = draftPosition.Z;
        EditControls.BeginFields();
        ImGui.TextUnformatted("Position");
        ScrubControls.Position("light-position", ref x, ref y, ref z, MathF.Min(ImGui.GetContentRegionAvail().X, 330f));

        var color = new Vector3(lightDraft.Color.R, lightDraft.Color.G, lightDraft.Color.B);
        ImGui.TextUnformatted("Colour");
        ImGui.SetNextItemWidth(MathF.Min(ImGui.GetContentRegionAvail().X, 330f));
        var colourChanged = ImGui.ColorEdit3("##light-colour", ref color,
            ImGuiColorEditFlags.Float | ImGuiColorEditFlags.DisplayRgb | ImGuiColorEditFlags.InputRgb);
        // UI 3 r2: the colour picker opens a popup; while the mouse is held there, the colour edit is still going.
        EditControls.RecordField("light-colour", colourChanged,
            ImGui.IsItemActive() || ImGui.IsMouseDown(ImGuiMouseButton.Left), ImGui.IsItemHovered(), wheel: false);

        float intensity = lightDraft.Intensity, range = lightDraft.Range;
        // Candidate S: value bars like Facing, each with an exact typed value; the draft validates the limits, as before.
        ImGui.TextUnformatted("Brightness");
        ScrubControls.Bar("light-brightness", ref intensity, LightLimits.MinimumIntensity, LightLimits.MaximumIntensity, "%.2f",
            $"Brightness ({LightLimits.MinimumIntensity} to {LightLimits.MaximumIntensity})", MathF.Min(ImGui.GetContentRegionAvail().X, 330f));
        ImGui.TextUnformatted("Range (yalms)");
        ScrubControls.Bar("light-range", ref range, LightLimits.MinimumRange, LightLimits.MaximumRange, "%.2f",
            $"Range in yalms ({LightLimits.MinimumRange} to {LightLimits.MaximumRange})", MathF.Min(ImGui.GetContentRegionAvail().X, 330f));
        if (!locked)
        {
            var step = StepEdit(light, scene, EditControls.EndFields());
            if (step.ApplyChange)
                lightDraft.Edit(new Vector3(x, y, z), new LightColor(color.X, color.Y, color.Z), intensity, range);
            if (step.Decision == EditDecision.Commit)
                CommitLightDraft();
        }
        ImGui.TextDisabled(EditControls.EditHint);
        if (draftMessage is { } note)
            ImGui.TextColored(Waiting, note);
    }

    private static LightPointPatch PositionPatch(Vector3 position) =>
        new(new Vector3State(position.X, position.Y, position.Z), null, null, null);

    /// <summary>UI 3 r1: a finished light edit: the existing validated draft, then one ApplyLight (origin Edit).</summary>
    private void CommitLightDraft()
    {
        var result = lightDraft.TryApply();
        switch (result.Status)
        {
            case FurnitureDraftApplyStatus.Ready:
                draftMessage = null;
                if (!connection.Gizmo.ApplyLight(result.Basis!, result.Patch!))
                {
                    lightDraft.Reset();
                    draftMessage = "Another change is in progress; not applied.";
                }
                break;
            case FurnitureDraftApplyStatus.NothingChanged:
                draftMessage = null;
                break;
            default:
                // Nothing is sent; the shared values are shown again.
                lightDraft.Reset();
                draftMessage = result.Message;
                break;
        }
    }

    /// <summary>
    /// The dye selector, styled after Brio's (idea only): the current
    /// dye as a swatch and name; a popup lists Default and the housing dyes
    /// this client can draw. Opening, hovering or scrolling sends nothing;
    /// picking a different dye sends exactly one stain update through the
    /// controller, which then locks all editing until the server's event.
    /// </summary>
    private void DrawDye(FurnitureState furniture, FurnitureCatalogRow? row)
    {
        ImGui.TextUnformatted("Dye");
        var dyeable = row is { IsDyeable: true };
        if (!dyeable && furniture.Stain == 0)
        {
            ImGui.SameLine();
            ImGui.TextDisabled("This item cannot be dyed.");
            return;
        }

        var known = connection.Stains.TryGet(furniture.Stain, out var current);
        if (!dyeable)
        {
            // A dye on an item this client cannot dye (from another client,
            // changed game data or bad data): it is not drawn here. Offer
            // only the way back to Default, never another dye.
            ImGui.SameLine();
            ImGui.TextColored(Bad, known ? current.Name : $"Dye {furniture.Stain}");
            ImGui.SameLine();
            ImGui.TextDisabled("(this item cannot be dyed here; not drawn)");
            if (ImGui.Button("Reset to Default##dye-reset"))
                PickDye(furniture, 0);
            return;
        }

        ImGui.SameLine();
        if (furniture.Stain == 0)
            DefaultSwatch();
        else
            ImGui.ColorButton("##dye-current", known ? Swatch(current.Swatch) : new Vector4(0, 0, 0, 1),
                ImGuiColorEditFlags.NoTooltip, new Vector2(ImGui.GetFrameHeight()));
        ImGui.SameLine();
        var label = furniture.Stain == 0 ? "Default" : known ? current.Name : $"Unknown dye {furniture.Stain}";
        if (ImGui.Button($"{label}##dye-open"))
            ImGui.OpenPopup("##dye-popup");
        if (row is { DyeCount: > 1 })
        {
            ImGui.SameLine();
            ImGui.TextDisabled("Primary dye only in this version.");
        }

        using var popup = ImRaii.Popup("##dye-popup");
        if (!popup.Success)
            return;
        using var list = ImRaii.Child("##dye-list", new Vector2(260, 320), false);
        if (!list.Success)
            return;
        if (DyeEntry("##dye-0", null, "Default (undyed)", furniture.Stain == 0))
            PickDye(furniture, 0);
        foreach (var entry in connection.Stains.Entries)
        {
            if (DyeEntry($"##dye-{entry.Id}", entry.Swatch, $"{entry.Name} ({entry.Id})", furniture.Stain == entry.Id))
                PickDye(furniture, entry.Id);
        }
    }

    private void PickDye(FurnitureState furniture, byte stain)
    {
        ImGui.CloseCurrentPopup();
        if (furniture.Stain == stain)
            return; // The dye it already has: nothing to send.
        if (!connection.Gizmo.ApplyStain(furniture, stain))
            draftMessage = "Another change is in progress; the dye was not changed.";
    }

    private static bool DyeEntry(string id, uint? swatch, string name, bool selected)
    {
        var size = new Vector2(ImGui.GetFrameHeight());
        var start = ImGui.GetCursorPos();
        var clicked = ImGui.Selectable(id, selected, ImGuiSelectableFlags.None, new Vector2(0, size.Y));
        var end = ImGui.GetCursorPos();
        if (ImGui.IsItemVisible())
        {
            ImGui.SetCursorPos(start);
            if (swatch is { } color)
                ImGui.ColorButton($"{id}-swatch", Swatch(color), ImGuiColorEditFlags.NoTooltip, size);
            else
                DefaultSwatch();
            ImGui.SameLine();
            ImGui.TextUnformatted(name);
            ImGui.SetCursorPos(end);
        }
        return clicked;
    }

    /// <summary>Default (undyed): an empty frame with a diagonal line.</summary>
    private static void DefaultSwatch()
    {
        var size = new Vector2(ImGui.GetFrameHeight());
        var min = ImGui.GetCursorScreenPos();
        ImGui.Dummy(size);
        var draw = ImGui.GetWindowDrawList();
        draw.AddRect(min, min + size, ImGui.GetColorU32(ImGuiCol.TextDisabled), 2f);
        draw.AddLine(min + new Vector2(3, size.Y - 3), min + new Vector2(size.X - 3, 3), ImGui.GetColorU32(ImGuiCol.TextDisabled));
    }

    private static Vector4 Swatch(uint rgb) =>
        new(((rgb >> 16) & 0xFF) / 255f, ((rgb >> 8) & 0xFF) / 255f, (rgb & 0xFF) / 255f, 1f);

    /// <summary>UI 3 r1: a finished furniture edit: the existing validated draft, then one ApplyTransform (origin Edit).</summary>
    private void CommitDraft()
    {
        var result = draft.TryApply();
        switch (result.Status)
        {
            case FurnitureDraftApplyStatus.Ready:
                draftMessage = null;
                if (!connection.Gizmo.ApplyTransform(result.Basis!, result.Position, result.Rotation))
                {
                    draft.Reset();
                    draftMessage = "Another change is in progress; not applied.";
                }
                break;
            case FurnitureDraftApplyStatus.NothingChanged:
                draftMessage = null;
                break;
            default:
                // Nothing is sent; the shared values are shown again.
                draft.Reset();
                draftMessage = result.Message;
                break;
        }
    }

    private void DrawGizmoControls(FurnitureGizmoView gizmo, bool canRotate)
    {
        GizmoModes.Toggle(connection.ShowGizmo, canRotate);
        if (gizmo.Phase != FurnitureGizmoPhase.Idle || connection.ShowGizmo.Shown)
            ImGui.TextDisabled(gizmo.Phase switch
            {
                FurnitureGizmoPhase.Dragging => "Dragging (only you see this until you let go).",
                FurnitureGizmoPhase.Committing => "Saving (waiting for the server)...",
                _ => "Drag the gizmo in the world.",
            });
        if (gizmo.Message is { } note)
            ImGui.TextColored(Waiting, note);
    }

    /// <summary>
    /// What is not drawn is listed in Scene here; this tab keeps one
    /// line with the furniture and light count.
    /// </summary>
    private void DrawNotDrawnLink()
    {
        var count = connection.Objects.Furniture.Unsupported.Count + connection.Objects.Lights.Unsupported.Count;
        if (SceneHere.NotDrawnLink(count) is { } link)
        {
            ImGui.Spacing();
            ImGui.TextColored(Bad, link);
        }
    }

    // ---- Helpers ---------------------------------------------------------

    /// <summary>
    /// One list row: a full-width selectable with the icon, the name and a
    /// dimmed detail line drawn over it. Returns true when clicked.
    /// </summary>
    private bool RowSelectable(string id, bool selected, float height, uint iconId, string name, string detail,
        bool isLight = false)
    {
        using var scope = ImRaii.PushId(id);
        var start = ImGui.GetCursorPos();
        var clicked = ImGui.Selectable("##row", selected, ImGuiSelectableFlags.None, new Vector2(0, height));
        var end = ImGui.GetCursorPos();
        if (ImGui.IsItemVisible())
        {
            ImGui.SetCursorPos(start);
            if (isLight)
                FurnitureIcons.DrawLight(height);
            else
                icons.Draw(iconId, height);
            ImGui.SameLine();
            using (ImRaii.Group())
            {
                ImGui.TextUnformatted(name);
                if (height >= ImGui.GetTextLineHeightWithSpacing() * 2)
                    ImGui.TextDisabled(detail);
                else
                {
                    ImGui.SameLine();
                    ImGui.TextDisabled(detail);
                }
            }
            ImGui.SetCursorPos(end);
        }
        return clicked;
    }

    private static string SourceName(FurnitureSource source) =>
        source == FurnitureSource.Outdoor ? "Outdoor" : "Indoor";

    private static Vector3 PositionOf(FurnitureState furniture) =>
        new(furniture.Position.X, furniture.Position.Y, furniture.Position.Z);

    private void Send(Task<ServerCommandResult> command, string? success)
    {
        Interlocked.Increment(ref pending);
        _ = command.ContinueWith(task =>
        {
            Interlocked.Decrement(ref pending);
            message = task.IsCompletedSuccessfully
                ? task.Result.Completed ? success : task.Result.Describe()
                : ServerCommandResult.NotSentText;
        }, TaskScheduler.Default);
    }
}

/// <summary>
/// A virtualized list body: ImGui's list clipper asks only for the rows that
/// are visible, so only those rows (and their icons) are processed.
/// </summary>
internal static class VirtualList
{
    internal static unsafe void Draw(int count, float rowHeight, Action<int> drawRow)
    {
        if (count <= 0)
            return;
        var pitch = rowHeight + ImGui.GetStyle().ItemSpacing.Y;
        var clipper = new ImGuiListClipperPtr(ImGuiNative.ImGuiListClipper());
        try
        {
            clipper.Begin(count, pitch);
            while (clipper.Step())
            {
                for (var index = clipper.DisplayStart; index < clipper.DisplayEnd; index++)
                    drawRow(index);
            }
            clipper.End();
        }
        finally
        {
            clipper.Destroy();
        }
    }
}
