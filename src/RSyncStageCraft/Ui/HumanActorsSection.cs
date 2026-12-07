using System.Numerics;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface.Utility.Raii;
using RSyncStageCraft.Adapters;
using RSyncStageCraft.Core.Actors;
using RSyncStageCraft.Core.Actors.Humans;
using RSyncStageCraft.Core.Connection;
using RSyncStageCraft.Core.Furniture;
using RSyncStageCraft.Core.Protocol;

namespace RSyncStageCraft.Ui;

/// <summary>
/// I1: shared human actors in the Actors tab. UI 1: the Actors
/// tab composes these parts itself (human rows first in its one Actors here
/// list, the selected human's properties, then Human actors). The steps and
/// sends are unchanged. Place one of the
/// owner's own published human looks where the player stands; list the
/// scene's humans with the host's own status; edit the owner's human
/// (position and facing, Move to me, Undo and Redo, the gizmo) and
/// delete it. Others' humans are read-only. Every send goes through HV-6's
/// run; what is drawn comes back through the event stream and the human host,
/// whose sequence this tab never touches. The coexistence checks only save a
/// request; the server's refusals are authoritative.
/// UI 2: each row's host status is its status dot (the notice on hover and
/// under the selected heading); the selected human's heading names its look,
/// Move to me, Delete (Confirm delete), Undo and Redo stay under it, and
/// the gizmo and typed fields are in a collapsed Details section.
/// Protocol 8: the selected human's settings hold its weapon visibility, the
/// Show sheathed weapon checkbox and Use saved look's setting, under Move to
/// me and Delete; another owner's human shows the setting read-only. A change
/// is one display update from the shown revision, allowed while the human is
/// spawned; every client then redraws it briefly at the same place.
/// OC (design r2): a row selects through the <see cref="SelectionCoordinator"/>
/// (one selection across both gizmos; it drops a human no longer here), the
/// row's detail is the host's compact stage text while the human is not
/// visible, and the selected human's editor is drawn by Object controls.
/// </summary>
internal sealed class HumanActorsSection
{
    private const float Row = 22f;
    private static readonly Vector4 Waiting = new(0.95f, 0.8f, 0.35f, 1f);
    private static readonly Vector4 Bad = new(0.95f, 0.45f, 0.4f, 1f);

    private readonly PluginConnection connection;
    private readonly Func<PlayerPose?> pose;
    private readonly SelectionCoordinator selection;
    private readonly HumanActorDraft draft = new();
    private readonly ActorDeleteConfirmation deletion = new();
    // UI 3 r1: apply-on-release for the selected human's fields.
    private readonly EditCommitSession edits = new();
    private volatile string? message;
    private string? draftMessage;
    private int pending;
    private int loading;

    internal HumanActorsSection(PluginConnection connection, Func<PlayerPose?> pose, SelectionCoordinator selection)
    {
        this.connection = connection;
        this.pose = pose;
        this.selection = selection;
    }

    /// <summary>The desired humans in the player's current scene (the host's scene rule).</summary>
    internal IReadOnlyList<HumanActorState> Here(SceneLocation? here) =>
        HumanActorsHere.In(connection.Runtime.HumanActors.Read(), here);

    /// <summary>Whether the HV-6 run and the human gizmo are composed (otherwise no human row or control is offered).</summary>
    internal bool Available => connection.HumanShared is not null && connection.HumanGizmo is not null;

    /// <summary>Once per frame, before any other part: the gizmo's pump, as the old section's Draw did first.</summary>
    internal void Begin() => connection.HumanGizmo?.Pump();

    /// <summary>This section's own sending line and last result.</summary>
    internal void DrawStatus()
    {
        if (Volatile.Read(ref pending) > 0)
            ImGui.TextDisabled("Sending...");
        if (message is { } text)
            ImGui.TextWrapped(text);
    }

    /// <summary>The Human actors part (UI 1 r1: titled as the requested order): look choice, Load my human looks and Place human here (unchanged checks).</summary>
    internal void DrawPlace(bool connected, SceneLocation? here, int creaturesHere)
    {
        ImGui.TextUnformatted("Human actors");
        if (connection.HumanShared is not { } run || connection.HumanGizmo is not { } gizmo)
        {
            ImGui.TextColored(Bad, HumanHostStatus.HostUnavailable);
            return;
        }
        DrawPlace(run, gizmo.View, connected, here, Here(here).Count, creaturesHere);
    }

    private void DrawPlace(HumanSharedActorRun run, HumanGizmoView gizmo, bool connected, SceneLocation? here, int humansHere, int creaturesHere)
    {
        // I1 r1: ownership by the signed-in id now, never the id the rows were classified with.
        var self = connection.Service.SelfUserId;
        var looks = connection.HumanLooks.Usable(self);
        var chosen = connection.HumanLooks.Chosen(self);
        ImGui.SetNextItemWidth(UiText.Scaled(240));
        if (ImGui.BeginCombo("Human look", chosen is null ? "Choose a published human look" : HumanLookChoice.Name(chosen)))
        {
            foreach (var look in looks)
            {
                using var id = ImRaii.PushId(look.Bundle.BundleId.Value);
                if (ImGui.Selectable(HumanLookChoice.Name(look), chosen?.Bundle.BundleId == look.Bundle.BundleId))
                    connection.HumanLooks.Choose(look.Bundle.BundleId);
            }
            ImGui.EndCombo();
        }
        ImGui.SameLine();
        var loadBlock = UiText.LoadLooksBlock(Volatile.Read(ref loading) > 0, connection.Appearance is not null);
        using (ImRaii.Disabled(loadBlock is not null))
        {
            if (ImGui.Button("Load my human looks"))
                Load();
        }
        // Grouped revision C5 (item 1): a disabled action names why on hover.
        HumanLookControls.ItemTooltip(loadBlock ?? "Lists your own published human looks from the server.");
        if (self is not { IsValid: true })
            ImGui.TextDisabled(HumanLookSelection.NotSignedIn);
        else if (connection.HumanLooks.Rows.Count > 0 && !connection.HumanLooks.IsLoadedFor(self))
            ImGui.TextDisabled(HumanLookSelection.LoadedForAnother);
        else if (looks.Count == 0)
            ImGui.TextDisabled("Only your own published human looks are listed. Upload and publish one in Appearances first.");

        // I1 r1: the host's lasting conditions (load refusal, latched STOP, retained holds) come first, from its cached snapshot.
        var blocked = run.PlaceBlock
            ?? PlaceBlock.Reason(connected, here is not null && pose() is not null, null, gizmo.CanEdit && connection.Gizmo.View.CanEdit)
            ?? (chosen is null ? "Choose one of your published human looks." : null)
            ?? HumanCoexistence.HumanPlaceRefusal(humansHere, creaturesHere);
        var placing = Volatile.Read(ref pending) > 0;
        using (ImRaii.Disabled(blocked is not null || placing))
        {
            if (ImGui.Button("Place human here") && chosen is not null && pose() is { } player)
                Send(run.PlaceLookAsync(here, chosen.Bundle.BundleId.Value, player.Position, player.Rotation),
                    $"Placed a human actor from \"{HumanLookChoice.Name(chosen)}\".");
        }
        // Grouped revision C5 (items 1 and 2): the hover names why Place is disabled (also while a change is waiting); the
        // longer guidance is on the marker beside it.
        HumanLookControls.ItemTooltip(blocked ?? (placing ? UiText.ActorPending
            : $"Where you stand, facing your way. Humans and creatures share at most {ActorCapacityPolicy.ActiveMaximumActorsPerScene} actors per scene, in any mix."));
        HumanLookControls.Info(UiText.PlaceNote);
        if (blocked is not null)
            ImGui.TextColored(Waiting, blocked);
    }

    /// <summary>
    /// UI 2 r1: the human gizmo's selection-change path for Confirm delete
    /// (see <see cref="ActorWindow.ObserveSelection"/>). UI 2 r2: an armed
    /// human that is no longer among this scene's humans (the same snapshot
    /// the rows read) also disarms it. OC: so does a session or account change.
    /// </summary>
    internal void ObserveSelection(SceneLocation? scene)
    {
        var selected = connection.HumanGizmo?.View.Selected;
        deletion.ObserveSelection(selected, scene,
            deletion.Armed is null || (selected is { } id && Here(scene).Any(human => human.ObjectId == id)),
            connection.Service.SessionSerial);
        // UI 3 r1: before any commit, even while the editor is hidden (the same rule as the other editors).
        // UI 3 r2: every frame, so an edit whose editor was not drawn (another tab, collapsed Details, closed, locked) is discarded too.
        if (edits.Observe(EditControls.ContextOf(connection,
                selected is { } shown ? Here(scene).FirstOrDefault(human => human.ObjectId == shown) : null, scene)))
            draft.Reset();
    }

    /// <summary>UI 3 r1: unload drops an unfinished field edit; nothing is sent.</summary>
    internal void DiscardEdits()
    {
        edits.Close();
        draft.Reset();
    }

    /// <summary>UI 2: the selected human among these rows, if any (the human gizmo's selection).</summary>
    internal HumanActorState? Selected(IReadOnlyList<HumanActorState> humans) =>
        connection.HumanGizmo is { } gizmo ? humans.FirstOrDefault(human => human.ObjectId == gizmo.View.Selected) : null;

    /// <summary>
    /// One human row of the Actors tab's Actors here list (UI 2: the host's own status
    /// as its dot). OC: a click selects through the coordinator; the detail is
    /// the host's compact stage text, or the distance once the human is visible.
    /// </summary>
    internal void DrawRow(HumanActorState human, PlayerPose? player)
    {
        if (connection.HumanShared is not { } run || connection.HumanGizmo is null)
            return;
        var self = connection.Service.SelfUserId;
        var status = run.HostStatus.Find(human.ObjectId);
        using var id = ImRaii.PushId(human.ObjectId.Value.ToString("N"));
        var isSelected = selection.Selected == human.ObjectId;
        ActorStatusDots.Draw(ActorStatusDots.ForHuman(status), Row);
        if (ImGui.Selectable($"{connection.HumanLooks.NameOf(human.AppearanceBundleId)}##human", isSelected, ImGuiSelectableFlags.None,
                new Vector2(0, Row)))
            selection.Select(isSelected ? null : human.ObjectId);
        ImGui.SameLine();
        var distance = player is null ? $"facing {HumanActorDraft.FacingOf(human):0} deg" : $"{Vector3.Distance(player.Position, PositionOf(human)):0.0} y away";
        ImGui.TextDisabled($"Human · {HumanHostStatus.Short(status) ?? distance}, {Owner(human, self)}");
    }

    /// <summary>
    /// The selected human's part, when a human is selected: read-only for
    /// another owner, otherwise its properties. False when no human is selected.
    /// </summary>
    internal bool DrawSelected(bool connected, IReadOnlyList<HumanActorState> humans, PlayerPose? player, SceneLocation place)
    {
        if (connection.HumanShared is not { } run || connection.HumanGizmo is not { } gizmo)
        {
            deletion.Disarm();
            return false;
        }
        var view = gizmo.View;
        var selected = humans.FirstOrDefault(human => human.ObjectId == view.Selected);
        // UI 2: a pending Confirm delete is only for the selected human in this scene.
        deletion.Sync(selected?.ObjectId, place);
        if (selected is null)
            return false;
        var self = connection.Service.SelfUserId;
        var status = run.HostStatus.Find(selected.ObjectId);
        if (!HumanActorsHere.IsEditableBy(selected, self))
        {
            DrawHeading(selected, status);
            ImGui.TextDisabled($"Owned by {HumanActorsHere.OwnerLabel(selected)}: read-only (only its owner can change it).");
            ImGui.TextDisabled(HumanWeaponDisplay.Describe(selected.WeaponVisibility, run.SavedWeaponOf(selected.AppearanceBundleId)));
            return true;
        }
        DrawProperties(run, gizmo, view, connected, selected, player, status, place);
        return true;
    }

    /// <summary>UI 2: the selected human's heading: its dot and look name, then the host's notice.</summary>
    private void DrawHeading(HumanActorState human, HumanHostObjectStatus? status)
    {
        var dot = ActorStatusDots.ForHuman(status);
        ActorStatusDots.Draw(dot, ImGui.GetTextLineHeight());
        ImGui.TextUnformatted($"{connection.HumanLooks.NameOf(human.AppearanceBundleId)} (Human)");
        ActorStatusDots.DrawReason(dot);
    }

    private void DrawProperties(HumanSharedActorRun run, HumanGizmoController gizmo, HumanGizmoView view, bool connected,
        HumanActorState human, PlayerPose? player, HumanHostObjectStatus? status, SceneLocation place)
    {
        DrawHeading(human, status);
        using var id = ImRaii.PushId("human-" + human.ObjectId.Value.ToString("N"));
        var locked = !connected || !view.CanEdit || Volatile.Read(ref pending) > 0;
        if (draft.ObjectId != human.ObjectId)
            draftMessage = null;
        draft.Sync(human, locked);
        // UI 3 r1: Apply and Reset are gone (fields save when finished); Undo and Redo join Move to me and Delete.
        // Grouped revision C5 (item 1): why the row's actions are disabled, from the same values that lock them.
        var lockedWhy = UiText.ActorBlock(connected, view.CanEdit, Volatile.Read(ref pending) > 0);
        using (ImRaii.Disabled(locked))
        {
            if (player is not null)
            {
                // Position only: the facing is kept.
                if (ImGui.Button("Move to me"))
                {
                    DiscardEdits();
                    if (!gizmo.Apply(human, player.Position, human.Yaw))
                        draftMessage = gizmo.View.Message ?? "Another change is in progress; not moved.";
                }
                HumanLookControls.ItemTooltip(lockedWhy ?? "Moves this human to where you stand; its facing is kept.");
                ImGui.SameLine();
            }
            if (deletion.Draw(human.ObjectId, place))
            {
                DiscardEdits();
                Send(run.DeleteHumanAsync(human), "Deleted the human actor. Its look stays in your catalogue.");
            }
        }
        DrawWeapon(run, human, locked);
        EditControls.DrawHistory(connection, human, locked, DiscardEdits, (target, origin) =>
            gizmo.Apply(human, target.Position, target.Yaw, origin));
        EditControls.DrawNotice(connection, human.ObjectId);
        if (draftMessage is { } typed)
            ImGui.TextColored(Waiting, typed);

        // Initially collapsed (ImGui keeps it open or closed for the session once toggled).
        if (!ImGui.CollapsingHeader("Details##human-details"))
            return;
        GizmoModes.Toggle(connection.ShowGizmo, canRotate: true);
        if (view.Phase != HumanGizmoPhase.Idle || connection.ShowGizmo.Shown)
            ImGui.TextDisabled(view.Phase switch
            {
                HumanGizmoPhase.Dragging => "Dragging the gizmo; the human moves when you let go and the server answers.",
                HumanGizmoPhase.Saving => "Saving (waiting for the server)...",
                _ => status?.Kind == HumanHostStatusKind.Visible ? "Drag the gizmo in the world." : "The gizmo is shown once the human is visible here.",
            });
        if (view.Message is { } note)
            ImGui.TextColored(Waiting, note);

        using (ImRaii.Disabled(locked))
        {
            var position = draft.Position;
            float x = position.X, y = position.Y, z = position.Z, facing = draft.Facing;
            EditControls.BeginFields();
            ImGui.TextUnformatted("Position");
            ScrubControls.Position("human-position", ref x, ref y, ref z, MathF.Min(ImGui.GetContentRegionAvail().X, 330f));
            ImGui.TextUnformatted("Facing (degrees)");
            ScrubControls.FacingBar("human", ref facing, MathF.Min(ImGui.GetContentRegionAvail().X, 330f));
            if (!locked)
            {
                // UI 3 r2: only the edited field's own change goes into the draft; its own completion commits it.
                var step = StepEdit(human, place, EditControls.EndFields());
                if (step.ApplyChange)
                    draft.Edit(new Vector3(x, y, z), facing);
                if (step.Decision == EditDecision.Commit)
                    CommitDraft(gizmo);
            }
            ImGui.TextDisabled(EditControls.EditHint);
        }
    }

    /// <summary>
    /// Protocol 8, the owner's human: Show sheathed weapon (on As saved look it
    /// shows the saved look's own value, with a note) and Use saved look's
    /// setting. Each sends one display update from the shown revision; nothing
    /// is recaptured and the look is not changed.
    /// </summary>
    private void DrawWeapon(HumanSharedActorRun run, HumanActorState human, bool locked)
    {
        var saved = run.SavedWeaponOf(human.AppearanceBundleId);
        var ticked = HumanWeaponDisplay.Ticked(human.WeaponVisibility, saved);
        using (ImRaii.Disabled(locked))
        {
            var shown = ticked;
            if (ImGui.Checkbox(HumanWeaponDisplay.CheckboxLabel + "##human-weapon", ref shown) && shown != ticked)
            {
                DiscardEdits();
                var value = HumanWeaponDisplay.Toggled(ticked);
                Send(run.SendDisplayAsync(human, value),
                    value == HumanWeaponVisibility.Shown ? "The sheathed weapon is shown." : "The sheathed weapon is hidden.");
            }
            if (HumanWeaponDisplay.Note(human.WeaponVisibility, saved) is { } note)
            {
                ImGui.SameLine();
                ImGui.TextDisabled(note);
            }
            ImGui.SameLine();
            var asSaved = human.WeaponVisibility == HumanWeaponVisibility.AsSavedLook;
            using (ImRaii.Disabled(asSaved))
            {
                if (ImGui.Button(HumanWeaponDisplay.UseSavedLabel + "##human-weapon-saved"))
                {
                    DiscardEdits();
                    Send(run.SendDisplayAsync(human, HumanWeaponVisibility.AsSavedLook), "The human uses its saved look's weapon setting.");
                }
            }
            // Grouped revision C5 (item 1): the weapon controls are unchanged; only the disabled button says why.
            if (locked || asSaved)
                HumanLookControls.ItemTooltip(asSaved ? UiText.AlreadySavedSetting : UiText.ActorBusy);
        }
        ImGui.TextDisabled(HumanWeaponDisplay.RedrawNotice);
    }

    /// <summary>UI 3 r1: cancellation first (context, then Escape), then completion, which makes the one apply call.</summary>
    private EditStep StepEdit(HumanActorState human, SceneLocation place, EditSignals signals)
    {
        if (EditControls.ContextOf(connection, human, place) is not { } context)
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

    // UI 3 r1: a finished edit: the existing validated draft, then one update through the gizmo's commit path.
    private void CommitDraft(HumanGizmoController gizmo)
    {
        var result = draft.TryApply();
        switch (result.Status)
        {
            case FurnitureDraftApplyStatus.Ready:
                draftMessage = gizmo.Apply(result.Basis!, result.Position, result.Yaw)
                    ? null
                    : gizmo.View.Message ?? "Another change is in progress; not applied.";
                if (draftMessage is not null)
                    draft.Reset();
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

    /// <summary>Lists the catalogue and classifies it (manifests only, with AllowHumanPackages), off the draw thread.</summary>
    private void Load()
    {
        if (connection.Appearance is not { } authoring || Interlocked.Exchange(ref loading, 1) != 0)
            return;
        var self = connection.Service.SelfUserId;
        var ticket = connection.HumanLooks.BeginLoad();
        _ = Task.Run(async () =>
        {
            try
            {
                // Live data root: one top-level storage operation, in the session this draw read.
                using var storage = await connection.EnterAppearanceAsync(authoring, CancellationToken.None).ConfigureAwait(false);
                var (result, rows) = await HumanLookCatalogue.LoadAsync(authoring.Client, self, CancellationToken.None).ConfigureAwait(false);
                if (result.Succeeded)
                {
                    // A newer load (from here or Appearances) already applied wins; this one is dropped.
                    connection.HumanLooks.CompleteLoad(ticket, self, rows);
                    message = null;
                }
                else
                {
                    message = result.Message;
                }
            }
            catch (Exception exception) when (exception is not OutOfMemoryException)
            {
                // The type only: an exception message may name a path.
                message = $"The human looks could not be loaded ({exception.GetType().Name}).";
            }
            finally
            {
                Volatile.Write(ref loading, 0);
            }
        });
    }

    private string Owner(HumanActorState human, RscUserId? self) =>
        HumanActorsHere.IsEditableBy(human, self) ? "yours" : $"owned by {HumanActorsHere.OwnerLabel(human)}";

    private static Vector3 PositionOf(HumanActorState human) => new(human.Position.X, human.Position.Y, human.Position.Z);

    private void Send(Task<ServerCommandResult> command, string success)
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
