using System.Numerics;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface.Utility.Raii;
using RSyncStageCraft.Adapters;
using RSyncStageCraft.Core.Actors;
using RSyncStageCraft.Core.Connection;
using RSyncStageCraft.Core.Furniture;
using RSyncStageCraft.Core.Protocol;
using RSyncStageCraft.Core.Receiver;
using RSyncStageCraft.Core.Actors.Humans;

namespace RSyncStageCraft.Ui;

/// <summary>
/// The Actors tab of the main window (a window of its own before,
/// hence the name). Actors: browse the creature catalogue (base-game monsters and
/// demihumans), place one where the player stands, pick the current target's
/// creature (read-only), and edit the actors at this place. Only the owner can
/// edit an actor: others' actors are listed read-only, and the server refuses
/// their edits anyway. Every change goes to the server; what is drawn comes
/// back through the event stream. Controls: the allowlisted loops and
/// clearing a loop. RSC has no freeze and no look-at.
/// The main window draws the connection and location banner, clears the
/// selection when the tab is left, and lists what is not drawn in Scene here.
/// <para>
/// UI 1 layout: one Actors here list on top (humans first, then creatures,
/// labelled Non-Human) with the combined count against the scene's actor
/// limit, then the selected actor's properties; then Human actors (Debug
/// only); then the creature browser under a Non-Human header, initially
/// collapsed. Selection, ownership, edit, gizmo and placement paths are the
/// existing ones.
/// </para>
/// <para>
/// UI 2: a status dot before each actor's name (the hosts' own per-object
/// status, the reason on hover and under the selected heading); the selected
/// actor's heading names it with its catalogue id, Move to me, Delete,
/// Undo and Redo (UI 3 r1) stay under it and the detailed controls are in a collapsed
/// Details section; Delete asks for Confirm delete; Place actor here sits
/// under the search, above the results. Scene here draws the same editor
/// through <see cref="DrawSelectedHere"/>.
/// </para>
/// <para>
/// OC (design r2): the selected actor's editor is drawn only by Object
/// controls, through <see cref="DrawSelectedHere"/>; while an object is
/// selected this tab shows "Editing in Object controls" under its list. A
/// row selects through the <see cref="SelectionCoordinator"/>, which also
/// drops a selection that is no longer here. Actors here shows five rows and
/// scrolls beyond them (humans first, as before).
/// </para>
/// </summary>
internal sealed class ActorWindow
{
    private const float CatalogueRow = 22f;
    private const float PlacedRow = 22f;
    /// <summary>OC (design r2, section 4): the rows a spawned-object list shows before it scrolls.</summary>
    internal const int VisibleRows = 5;
    internal const string ActorsHereTitle = "Actors here";
    internal const string NonHumanTitle = "Non-Human";
    internal const string NonHumanKind = "Non-Human";
    private static readonly Vector4 Good = new(0.45f, 0.85f, 0.45f, 1f);
    private static readonly Vector4 Waiting = new(0.95f, 0.8f, 0.35f, 1f);
    private static readonly Vector4 Bad = new(0.95f, 0.45f, 0.4f, 1f);

    private readonly PluginConnection connection;
    private readonly Func<ClientPlace?> location;
    private readonly Func<PlayerPose?> pose;
    private readonly ActorDraft draft = new();
    private readonly ActorDeleteConfirmation deletion = new();
    // UI 3 r1: apply-on-release for the selected creature's fields.
    private readonly EditCommitSession edits = new();
    private string search = string.Empty;
    private string appliedSearch = string.Empty;
    private ActorCatalogEntry[] rows;
    private uint? selectedBase;
    private string? targetMessage;
    private string? draftMessage;
    private volatile string? message;
    private int pending;
    // I1: shared human actors.
    private readonly HumanActorsSection humans;
    // OC: the one selection, and the list's scroll to a selection made elsewhere.
    private readonly SelectionCoordinator selection;
    private readonly ListFollow follow = new();

    internal ActorWindow(PluginConnection connection, Func<ClientPlace?> location, Func<PlayerPose?> pose, SelectionCoordinator selection)
    {
        this.connection = connection;
        this.location = location;
        this.pose = pose;
        this.selection = selection;
        rows = connection.ActorCatalog.Entries.ToArray();
        humans = new HumanActorsSection(connection, pose, selection);
    }

    /// <summary>Draws the tab's content. The main window handles scrolling over scrub fields.</summary>
    internal void Draw()
    {
        var connected = connection.Service.Status.IsConnected;
        var here = location()?.Scene;
        humans.Begin();
        DrawMessages();

        ImGui.Spacing();
        ImGui.Separator();
        DrawPlaced(connected, here);
        ImGui.Spacing();
        ImGui.Separator();
        humans.DrawPlace(connected, here, CreaturesHere(here));
        ImGui.Spacing();
        ImGui.Separator();
        // Initially collapsed (ImGui keeps it open or closed for the session once toggled).
        if (ImGui.CollapsingHeader(NonHumanTitle + "##actors-non-human"))
            DrawCatalogue(connected, here);
        DrawNotDrawnLink();
    }

    /// <summary>
    /// OC (design r2, 3.4): the selected actor's editor at this place (a
    /// non-human or a human, the human's weapon controls included), drawn by
    /// Object controls only, with the same ownership rule. False when no
    /// actor here is selected.
    /// </summary>
    internal bool DrawSelectedHere()
    {
        var connected = connection.Service.Status.IsConnected;
        if (location()?.Scene is not { } place)
            return false;
        // The human gizmo's pump, as the tab's draw did (idempotent; the overlay also pumps every frame).
        humans.Begin();
        IReadOnlyList<HumanActorState> humanRows = humans.Available ? humans.Here(place) : Array.Empty<HumanActorState>();
        var anyHuman = humans.Selected(humanRows) is not null;
        var placed = ActorsAt(place);
        if (!anyHuman && placed.All(actor => actor.ObjectId != connection.Gizmo.View.Selected))
        {
            deletion.Disarm();
            return false;
        }
        DrawMessages();
        return DrawSelection(connected, place, placed, humanRows, pose());
    }

    /// <summary>
    /// UI 2 r1: every frame, from the plugin's draw whether or not any editor
    /// is drawn: a selection or scene change disarms Confirm delete (the
    /// non-human's and, in Debug, the human's). UI 2 r2: so does an armed
    /// target that is no longer in this scene's desired actors (checked only
    /// while armed).
    /// </summary>
    internal void ObserveSelection()
    {
        var scene = location()?.Scene;
        var selected = connection.Gizmo.View.Selected;
        // OC: a session or account change also disarms, even while the object is still desired.
        deletion.ObserveSelection(selected, scene, deletion.Armed is null || NonHumanHere(selected, scene), connection.Service.SessionSerial);
        // UI 3 r1: before any commit, even while the editor is hidden: a selection, scene, connection,
        // session or history change, or a newer revision of the actor, cancels an open field edit.
        // UI 3 r2: every frame, so an edit whose editor was not drawn (another tab, collapsed Details, closed, locked) is discarded too.
        if (edits.Observe(EditControls.ContextOf(connection, NonHumanStateHere(selected, scene), scene)))
            draft.Reset();
        humans.ObserveSelection(scene);
    }

    /// <summary>UI 3 r1: unload drops an unfinished field edit; nothing is sent.</summary>
    internal void DiscardEdits()
    {
        edits.Close();
        draft.Reset();
        humans.DiscardEdits();
    }

    private ActorState? NonHumanStateHere(RscObjectId? objectId, SceneLocation? scene) =>
        objectId is { } id && scene is { } place
            ? connection.Runtime.DesiredLocalObjects().OfType<ActorState>()
                .FirstOrDefault(actor => actor.ObjectId == id && actor.Location == place)
            : null;

    /// <summary>UI 2 r2: whether this id is a desired non-human of this scene (the same snapshot the list reads).</summary>
    private bool NonHumanHere(RscObjectId? objectId, SceneLocation? scene) =>
        objectId is { } id && scene is { } place &&
        connection.Runtime.DesiredLocalObjects().OfType<ActorState>().Any(actor => actor.ObjectId == id && actor.Location == place);

    private void DrawMessages()
    {
        if (Volatile.Read(ref pending) > 0)
            ImGui.TextDisabled("Sending...");
        if (message is { } text)
            ImGui.TextWrapped(text);
        humans.DrawStatus();
    }

    private ActorState[] ActorsAt(SceneLocation place) => connection.Runtime.DesiredLocalObjects()
        .OfType<ActorState>()
        .Where(actor => actor.Location == place)
        .OrderBy(actor => actor.ObjectId.Value)
        .ToArray();

    /// <summary>UI 2: this client's status dot for one non-human.</summary>
    private ActorDot DotOf(ActorState actor) => ActorStatusDots.ForNonHuman(
        connection.Objects.IsDrawn(actor.ObjectId),
        ActorStatusDots.ReportFor(connection.Objects.Actors?.Unsupported, actor.ObjectId),
        ActorNotices.Hidden(connection.CurrentSuppression));

    /// <summary>I1: the creatures at this place, for the coexistence checks (the shared limit of actors).</summary>
    private int CreaturesHere(SceneLocation? here) =>
        here is not { } place ? 0 : connection.Runtime.DesiredLocalObjects().OfType<ActorState>().Count(actor => actor.Location == place);

    // ---- Catalogue -------------------------------------------------------

    private void DrawCatalogue(bool connected, SceneLocation? here)
    {
        ImGui.TextDisabled("Base-game monsters and demihumans.");
        ImGui.SetNextItemWidth(240);
        ImGui.InputTextWithHint("##actor-search", "Name, model (m0024) or #row", ref search, 64);
        if (!string.Equals(search, appliedSearch, StringComparison.Ordinal))
        {
            appliedSearch = search;
            rows = connection.ActorCatalog.Search(search).ToArray();
        }
        ImGui.SameLine();
        if (ImGui.Button("Use my target"))
        {
            // Read-only: reads the current target, never changes it.
            var picked = connection.ReadTargetCreature();
            if (picked.Plan is { } plan)
            {
                selectedBase = plan.BNpcBaseId;
                targetMessage = null;
            }
            else
            {
                targetMessage = picked.NotDrawnReason;
            }
        }
        if (ImGui.IsItemHovered())
            ImGui.SetTooltip("Selects the creature you have targeted (a supported monster or demihuman).\nYour target is only read, never changed.");
        if (targetMessage is { } note)
            ImGui.TextColored(Waiting, note);

        // UI 2: the selected creature and Place actor here directly under the search, above the results.
        DrawCatalogueSelection(connected, here);

        ImGui.Spacing();
        ImGui.TextDisabled(rows.Length == 1 ? "1 creature" : $"{rows.Length} creatures");
        using (var list = ImRaii.Child("##actor-catalogue", new Vector2(-1, 200), true))
        {
            if (list.Success)
            {
                VirtualList.Draw(rows.Length, CatalogueRow, index =>
                {
                    var row = rows[index];
                    using var id = ImRaii.PushId(row.BNpcBaseId.ToString(System.Globalization.CultureInfo.InvariantCulture));
                    if (ImGui.Selectable($"{row.DisplayName}##row", selectedBase == row.BNpcBaseId,
                            ImGuiSelectableFlags.None, new Vector2(0, CatalogueRow)))
                        selectedBase = row.BNpcBaseId;
                    if (row.Names.Count > 0)
                    {
                        ImGui.SameLine();
                        ImGui.TextDisabled(row.Label);
                    }
                });
            }
        }
    }

    private void DrawCatalogueSelection(bool connected, SceneLocation? here)
    {
        if (selectedBase is not { } baseId)
        {
            ImGui.TextDisabled("Selected: none. Select a creature below to place it.");
            return;
        }
        var resolved = connection.ActorResolver.Resolve(baseId);
        if (resolved.Plan is not { } chosen)
        {
            ImGui.TextUnformatted($"Selected: #{baseId}");
            ImGui.TextColored(Bad, resolved.NotDrawnReason ?? ActorAppearanceResolver.UnknownCreature);
            return;
        }
        var name = connection.ActorCatalog.TryGet(baseId, out var entry) ? entry.DisplayName : chosen.KindName;
        ImGui.TextUnformatted($"Selected: {name} (#{baseId})");
        ImGui.TextDisabled($"{chosen.KindName} · {chosen.ModelCode} · shared as #{baseId}");

        var blocked = PlaceBlock.Reason(connected, here is not null && pose() is not null, null,
            connection.Gizmo.View.CanEdit);
        // Coexistence: with a human here, humans and creatures share the actor limit; nothing is sent when it is full (the server refuses it anyway).
        var coexistence = blocked is null ? HumanCoexistence.CreaturePlaceRefusal(humans.Here(here).Count, CreaturesHere(here)) : null;
        blocked ??= coexistence;
        using (ImRaii.Disabled(blocked is not null))
        {
            if (ImGui.Button("Place actor here"))
            {
                var player = pose()!;
                Send(connection.Editor.PlaceActorAsync(here, baseId, player.Position, player.Rotation),
                    $"Placed {name}.");
            }
        }
        if (ImGui.IsItemHovered(ImGuiHoveredFlags.AllowWhenDisabled))
            ImGui.SetTooltip(blocked ??
                $"Where you stand, facing your way, at scale 1. At most {ActorCapacityPolicy.ActiveMaximumActorsPerScene} actors per scene.");
        if (coexistence is not null)
            ImGui.TextColored(Waiting, coexistence);
    }

    // ---- Placed actors and properties ------------------------------------

    private void DrawPlaced(bool connected, SceneLocation? here)
    {
        ImGui.TextUnformatted(ActorsHereTitle);
        if (here is not { } place)
        {
            ImGui.TextDisabled("Unknown location.");
            return;
        }

        var placed = ActorsAt(place);
        var humansHere = humans.Here(here);
        // Rows only with the human host composed (as before); the count is the scene's either way.
        IReadOnlyList<HumanActorState> humanRows = humans.Available ? humansHere : Array.Empty<HumanActorState>();
        ImGui.TextDisabled(ActorsHereCounts.Text(humansHere.Count, placed.Length));
        // This client's drawing is reported apart from the scene's counts.
        ImGui.TextDisabled($"{connection.Objects.Actors?.OwnedCount ?? 0} non-human drawn on this client.");
        if (ActorNotices.Hidden(connection.CurrentSuppression) is { } hidden)
            ImGui.TextColored(Waiting, hidden);
        if (ActorNotices.LeftUntouched(connection.Objects.Actors?.Abandoned.Count ?? 0) is { } orphaned)
            ImGui.TextColored(new Vector4(1f, 0.75f, 0.3f, 1f), orphaned);
        // OC: a selection that is no longer here is dropped by the coordinator every frame, for every kind.
        var lines = humanRows.Count + placed.Length;
        if (lines == 0)
        {
            deletion.Disarm();
            ObjectControlsPlaceholder.Draw(selection);
            return;
        }

        var player = pose();
        var self = connection.Service.SelfUserId;
        // OC (section 4): five rows, scrolling beyond five, virtualized; humans first, then non-humans.
        var pitch = PlacedRow + ImGui.GetStyle().ItemSpacing.Y;
        var height = ListHeight(lines);
        using (var list = ImRaii.Child("##actor-placed", new Vector2(-1, height), true))
        {
            if (list.Success)
            {
                var chosen = selection.Selected;
                var index = chosen is null ? -1 : IndexOf(humanRows, placed, chosen.Value);
                if (follow.Due(selection.Changes, index, pitch, ImGui.GetScrollY(), height - ImGui.GetStyle().WindowPadding.Y * 2) is { } scroll)
                    ImGui.SetScrollY(scroll);
                VirtualList.Draw(lines, PlacedRow, row =>
                {
                    if (row < humanRows.Count)
                        humans.DrawRow(humanRows[row], player);
                    else
                        DrawNonHumanRow(placed[row - humanRows.Count], player, self);
                });
            }
        }

        ImGui.Spacing();
        // OC (3.4): the selected actor's editor is in Object controls.
        if (!ObjectControlsPlaceholder.Draw(selection))
            ImGui.TextDisabled("Select an actor above to edit it.");
    }

    /// <summary>OC (section 4): a list's height for its rows, five at most.</summary>
    internal static float ListHeight(int lines) =>
        Math.Min(lines, VisibleRows) * (PlacedRow + ImGui.GetStyle().ItemSpacing.Y) + ImGui.GetStyle().WindowPadding.Y * 2;

    private static int IndexOf(IReadOnlyList<HumanActorState> humanRows, ActorState[] placed, RscObjectId chosen)
    {
        for (var index = 0; index < humanRows.Count; index++)
        {
            if (humanRows[index].ObjectId == chosen)
                return index;
        }
        var actor = Array.FindIndex(placed, candidate => candidate.ObjectId == chosen);
        return actor < 0 ? -1 : humanRows.Count + actor;
    }

    /// <summary>One non-human row of Actors here: its dot, name, kind, distance and owner; a click selects through the coordinator.</summary>
    private void DrawNonHumanRow(ActorState actor, PlayerPose? player, RscUserId? self)
    {
        using var id = ImRaii.PushId(actor.ObjectId.Value.ToString("N"));
        var isSelected = selection.Selected == actor.ObjectId;
        var detail = player is null
            ? $"facing {ActorDraft.FacingOf(actor):0} deg"
            : $"{Vector3.Distance(player.Position, PositionOf(actor)):0.0} y away";
        var owner = IsMine(actor, self) ? "yours" : $"owned by {OwnerLabel(actor)}";
        ActorStatusDots.Draw(DotOf(actor), PlacedRow);
        if (ImGui.Selectable($"{NameOf(actor)}##row", isSelected, ImGuiSelectableFlags.None, new Vector2(0, PlacedRow)))
            selection.Select(isSelected ? null : actor.ObjectId);
        ImGui.SameLine();
        ImGui.TextDisabled($"{NonHumanKind} · {detail}, {owner}");
    }

    /// <summary>
    /// The selected actor's part (Object controls): the selected human's, or
    /// the selected non-human's (OC: one selection, so never both); another
    /// owner's actor is read-only. False when no actor is selected.
    /// </summary>
    private bool DrawSelection(bool connected, SceneLocation place, ActorState[] placed, IReadOnlyList<HumanActorState> humanRows, PlayerPose? player)
    {
        var gizmo = connection.Gizmo.View;
        var self = connection.Service.SelfUserId;
        var humanShown = false;
        humanShown = humans.DrawSelected(connected, humanRows, player, place);
        var selected = placed.FirstOrDefault(actor => actor.ObjectId == gizmo.Selected);
        // UI 2: a pending Confirm delete is only for the selected actor in this scene.
        deletion.Sync(selected?.ObjectId, place);
        if (selected is null)
            return humanShown;
        if (humanShown)
            ImGui.Spacing();
        if (!IsMine(selected, self))
        {
            DrawHeading(selected);
            ImGui.TextDisabled($"Owned by {OwnerLabel(selected)}: read-only (only its owner can change it).");
            return true;
        }
        DrawProperties(connected, place, selected, gizmo, player);
        return true;
    }

    /// <summary>UI 2: the selected actor's heading: its dot, name and catalogue id, then the dot's reason.</summary>
    private void DrawHeading(ActorState actor)
    {
        var dot = DotOf(actor);
        ActorStatusDots.Draw(dot, ImGui.GetTextLineHeight());
        ImGui.TextUnformatted($"{NameOf(actor)} (#{actor.BNpcBaseId})");
        ActorStatusDots.DrawReason(dot);
    }

    /// <summary>
    /// The selected own actor. UI 2: the heading (name and catalogue id),
    /// then Move to me, Delete (Confirm delete), Undo and Redo, outside the
    /// collapse; the collapsed Details hold the kind and model, Show gizmo,
    /// the typed X/Y/Z, Facing and Scale and the controls. UI 3 r1: a finished
    /// field edit sends exactly one update from the shown revision (Esc,
    /// a selection or scene change cancels it) and locks editing until the
    /// server's event.
    /// </summary>
    private void DrawProperties(bool connected, SceneLocation place, ActorState actor, FurnitureGizmoView gizmo, PlayerPose? player)
    {
        DrawHeading(actor);
        using var id = ImRaii.PushId(actor.ObjectId.Value.ToString("N"));

        var locked = !connected || !gizmo.CanEdit || Volatile.Read(ref pending) > 0;
        if (draft.ObjectId != actor.ObjectId)
            draftMessage = null;
        draft.Sync(actor, locked);

        // UI 3 r1: Apply and Reset are gone (fields save when finished); Undo and Redo join Move to me
        // and Delete. Move to me takes the gizmo's apply path (one edit).
        using (ImRaii.Disabled(locked))
        {
            if (player is not null)
            {
                if (ImGui.Button("Move to me"))
                {
                    DiscardEdits();
                    if (!connection.Gizmo.ApplyActor(actor, new ActorTransformPatch(
                            new Vector3State(player.Position.X, player.Position.Y, player.Position.Z), null, null)))
                        draftMessage = "Another change is in progress; not moved.";
                }
                ImGui.SameLine();
            }
            if (deletion.Draw(actor.ObjectId, place))
            {
                DiscardEdits();
                Send(connection.Editor.DeleteAsync(actor), "Deleted the actor.");
            }
        }
        // Undo sends the transform only: the actor's controls are kept.
        EditControls.DrawHistory(connection, actor, locked, DiscardEdits, (target, origin) =>
            connection.Gizmo.ApplyActor(actor, new ActorTransformPatch(
                new Vector3State(target.Position.X, target.Position.Y, target.Position.Z), target.Yaw, target.Scale), origin));
        EditControls.DrawNotice(connection, actor.ObjectId);
        if (draftMessage is { } note)
            ImGui.TextColored(Waiting, note);

        // Initially collapsed (ImGui keeps it open or closed for the session once toggled).
        if (!ImGui.CollapsingHeader("Details##actor-details"))
            return;
        if (connection.ActorResolver.Resolve(actor.BNpcBaseId).Plan is { } plan)
            ImGui.TextDisabled($"{plan.KindName} · {plan.ModelCode} · #{actor.BNpcBaseId}");
        DrawGizmoControls(gizmo);
        using (ImRaii.Disabled(locked))
        {
            var position = draft.Position;
            float x = position.X, y = position.Y, z = position.Z, facing = draft.Facing, scale = draft.Scale;
            EditControls.BeginFields();
            ImGui.TextUnformatted("Position");
            ScrubControls.Position("actor-position", ref x, ref y, ref z, MathF.Min(ImGui.GetContentRegionAvail().X, 330f));
            ImGui.TextUnformatted("Facing (degrees)");
            ScrubControls.FacingBar("actor", ref facing, MathF.Min(ImGui.GetContentRegionAvail().X, 330f));
            // UI 3: a value bar with an exact typed value (no label gap); the draft still validates the bounds.
            ImGui.TextUnformatted("Scale");
            ScrubControls.Bar("actor-scale", ref scale, ActorLimits.MinimumScale, ActorLimits.MaximumScale, "%.3f",
                $"Scale ({ActorLimits.MinimumScale} to {ActorLimits.MaximumScale})", MathF.Min(ImGui.GetContentRegionAvail().X, 330f));
            if (!locked)
            {
                // UI 3 r2: only the edited field's own change goes into the draft; its own completion commits it.
                var step = StepEdit(actor, place, EditControls.EndFields());
                if (step.ApplyChange)
                    draft.Edit(new Vector3(x, y, z), facing, scale);
                if (step.Decision == EditDecision.Commit)
                    CommitDraft();
            }
            ImGui.TextDisabled(EditControls.EditHint);
        }
        using (ImRaii.PushId("controls"))
            DrawControls(connected, actor);
    }

    // The row's ActionTimeline key from this client's game data, or its number.
    private string Describe(ushort timelineId) =>
        connection.Objects.Actors?.TimelineKey(timelineId) ?? $"row {timelineId}";

    /// <summary>
    /// The selected own actor's controls, shown disabled with the reason
    /// while this client cannot apply them: animation offering only the loops
    /// the curated allowlist verified for this creature on this game version,
    /// plus clearing it. No freeze and no look-at (removed).
    /// Every change is one update from the shown revision; the server refuses
    /// anything else.
    /// </summary>
    private void DrawControls(bool connected, ActorState actor)
    {
        ImGui.Spacing();
        ImGui.TextUnformatted("Controls");
        // The same verified availability synchronized actors use.
        var offer = connection.Objects.Actors?.ControlOfferFor(actor.BNpcBaseId) ??
            ActorControlOffer.None(ActorLocalObjectHost.ControlsUnavailableReason);
        var busy = !connected || Volatile.Read(ref pending) > 0;
        var controls = actor.Controls;

        // Animation: verified (allowlisted) loops for this creature only.
        // One-shots are not supported and never offered.
        ImGui.TextUnformatted("Animation");
        ImGui.SameLine();
        var allowed = offer.Animations;
        var current = controls.TimelineId is { } row
            ? allowed.FirstOrDefault(entry => entry.TimelineId == row) is { } known
                ? $"{Describe(known.TimelineId)} (#{row}, loop)"
                : $"#{row}"
            : "none";
        ImGui.TextDisabled(current);
        if (offer.AnimationUnavailable is { } why)
            ImGui.TextDisabled(why + ".");
        else if (allowed.Count == 0)
            ImGui.TextDisabled("No verified animations for this creature.");
        foreach (var entry in allowed)
        {
            using var rowId = ImRaii.PushId($"anim-{entry.TimelineId}");
            using (ImRaii.Disabled(busy))
            {
                if (ImGui.SmallButton("Loop"))
                    Send(connection.Editor.SetActorControlsAsync(actor,
                            new ActorControlPatch(null, null, false, entry.TimelineId, false)),
                        $"Playing {Describe(entry.TimelineId)}.");
            }
            ImGui.SameLine();
            ImGui.TextUnformatted($"{Describe(entry.TimelineId)} (#{entry.TimelineId}, loop)");
        }
        using (ImRaii.Disabled(busy || controls.TimelineId is null))
        {
            if (ImGui.Button("Clear animation"))
                Send(connection.Editor.SetActorControlsAsync(actor, new ActorControlPatch(null, null, false, null, true)),
                    "Animation cleared.");
        }
    }

    /// <summary>
    /// UI 3 r1: after the fields were drawn: cancellation first (context,
    /// then Escape), then completion, which makes the one apply call.
    /// </summary>
    private EditStep StepEdit(ActorState actor, SceneLocation place, EditSignals signals)
    {
        if (EditControls.ContextOf(connection, actor, place) is not { } context)
        {
            if (edits.IsOpen)
                DiscardEdits();
            return EditStep.Nothing;
        }
        var step = edits.Step(context, signals);
        if (step.Decision == EditDecision.Discard)
        {
            draft.Reset();
            draftMessage = null;
        }
        return step;
    }

    /// <summary>UI 3 r1: a finished actor edit: the existing validated draft, then one ApplyActor (origin Edit).</summary>
    private void CommitDraft()
    {
        var result = draft.TryApply();
        switch (result.Status)
        {
            case FurnitureDraftApplyStatus.Ready:
                draftMessage = null;
                if (!connection.Gizmo.ApplyActor(result.Basis!, result.Patch!))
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

    private void DrawGizmoControls(FurnitureGizmoView gizmo)
    {
        GizmoModes.Toggle(connection.ShowGizmo, canRotate: true);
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
    /// line with the actor count.
    /// </summary>
    private void DrawNotDrawnLink()
    {
        if (SceneHere.NotDrawnLink(connection.Objects.Actors?.Unsupported.Count ?? 0) is { } link)
        {
            ImGui.Spacing();
            ImGui.TextColored(Bad, link);
        }
    }

    // ---- Helpers ---------------------------------------------------------

    // Editable strictly by stable id; the display name is only the label.
    private static bool IsMine(ActorState actor, RscUserId? self) => ActorOwnership.IsEditableBy(actor, self);

    private string OwnerLabel(ActorState actor) => ActorOwnership.OwnerLabel(actor, connection.Service.OwnerDisplayName);

    private string NameOf(ActorState actor) =>
        connection.ActorCatalog.TryGet(actor.BNpcBaseId, out var entry) ? entry.DisplayName : $"Creature #{actor.BNpcBaseId}";

    private static Vector3 PositionOf(ActorState actor) => new(actor.Position.X, actor.Position.Y, actor.Position.Z);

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
/// UI 1: the Actors here count line. The scene's desired actors only (humans
/// and creatures share the actor limit, in any mix: C20 has no separate human
/// cap); this client's drawing, pending or
/// unresolved places are reported separately and never change these numbers.
/// </summary>
internal static class ActorsHereCounts
{
    internal static string Text(int humans, int nonHumans) =>
        $"{humans + nonHumans} of at most {ActorCapacityPolicy.ActiveMaximumActorsPerScene} actors · " +
        $"Human {humans} · {ActorWindow.NonHumanKind} {nonHumans}";
}
