#if RSC_DEVELOPMENT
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
/// I1 (Debug only): shared human actors in the Actors tab. UI 1: the Actors
/// tab composes these parts itself (human rows first in its one Actors here
/// list, the selected human's properties, then Human actors). The steps and
/// sends are unchanged. Place one of the
/// owner's own published human looks where the player stands; list the
/// scene's humans with the host's own status; edit the owner's human
/// (position and facing, Move to me, Apply, the gizmo's Move and Rotate) and
/// delete it. Others' humans are read-only. Every send goes through HV-6's
/// run; what is drawn comes back through the event stream and the human host,
/// whose sequence this tab never touches. The coexistence checks only save a
/// request; the server's refusals are authoritative.
/// </summary>
internal sealed class HumanActorsSection
{
    private const float Row = 22f;
    private static readonly Vector4 Good = new(0.45f, 0.85f, 0.45f, 1f);
    private static readonly Vector4 Waiting = new(0.95f, 0.8f, 0.35f, 1f);
    private static readonly Vector4 Bad = new(0.95f, 0.45f, 0.4f, 1f);

    private readonly PluginConnection connection;
    private readonly Func<PlayerPose?> pose;
    private readonly HumanActorDraft draft = new();
    private volatile string? message;
    private string? draftMessage;
    private int pending;
    private int loading;

    internal HumanActorsSection(PluginConnection connection, Func<PlayerPose?> pose)
    {
        this.connection = connection;
        this.pose = pose;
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
        ImGui.SetNextItemWidth(240);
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
        using (ImRaii.Disabled(Volatile.Read(ref loading) > 0 || connection.Appearance is null))
        {
            if (ImGui.Button("Load my human looks"))
                Load();
        }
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
        using (ImRaii.Disabled(blocked is not null || Volatile.Read(ref pending) > 0))
        {
            if (ImGui.Button("Place human here") && chosen is not null && pose() is { } player)
                Send(run.PlaceLookAsync(here, chosen.Bundle.BundleId.Value, player.Position, player.Rotation),
                    $"Placed a human actor from \"{HumanLookChoice.Name(chosen)}\".");
        }
        if (blocked is not null)
            ImGui.TextColored(Waiting, blocked);
        else if (ImGui.IsItemHovered(ImGuiHoveredFlags.AllowWhenDisabled))
            ImGui.SetTooltip($"Where you stand, facing your way. At most one human actor per scene; with creatures, at most {ActorCapacityPolicy.ActiveMaximumActorsPerScene} actors in all.");
    }

    /// <summary>
    /// The shared selection rules, unchanged: a human picked in Scene here is
    /// taken over from the creature gizmo, and a selected human no longer here
    /// is cleared.
    /// </summary>
    internal void SyncSelection(IReadOnlyList<HumanActorState> humans)
    {
        if (connection.HumanGizmo is not { } gizmo)
            return;
        if (connection.Gizmo.View.Selected is { } picked && humans.Any(human => human.ObjectId == picked))
        {
            connection.Gizmo.Select(null);
            gizmo.Select(picked);
        }
        if (gizmo.View.Selected is { } chosen && humans.All(human => human.ObjectId != chosen))
            gizmo.Select(null);
    }

    /// <summary>The human rows of the Actors here list (each with the host's own status line).</summary>
    internal void DrawRows(IReadOnlyList<HumanActorState> humans, PlayerPose? player)
    {
        if (connection.HumanShared is not { } run || connection.HumanGizmo is not { } gizmo)
            return;
        var view = gizmo.View;
        var self = connection.Service.SelfUserId;
        var status = run.HostStatus;
        foreach (var human in humans)
        {
            using var id = ImRaii.PushId(human.ObjectId.Value.ToString("N"));
            var isSelected = view.Selected == human.ObjectId;
            if (ImGui.Selectable($"{connection.HumanLooks.NameOf(human.AppearanceBundleId)}##human", isSelected, ImGuiSelectableFlags.None,
                    new Vector2(0, Row)))
            {
                gizmo.Select(isSelected ? null : human.ObjectId);
                connection.Gizmo.Select(null);
            }
            ImGui.SameLine();
            var distance = player is null ? $"facing {HumanActorDraft.FacingOf(human):0} deg" : $"{Vector3.Distance(player.Position, PositionOf(human)):0.0} y away";
            ImGui.TextDisabled($"Human · {distance}, {Owner(human, self)}");
            var notice = status.Find(human.ObjectId);
            ImGui.TextColored(notice?.Kind == HumanHostStatusKind.Visible ? Good
                : notice?.Kind is HumanHostStatusKind.Stopped or HumanHostStatusKind.Removed ? Bad : Waiting,
                "  " + HumanHostStatus.Notice(notice));
        }
    }

    /// <summary>
    /// The selected human's part, when a human is selected: read-only for
    /// another owner, otherwise its properties. False when no human is selected.
    /// </summary>
    internal bool DrawSelected(bool connected, IReadOnlyList<HumanActorState> humans, PlayerPose? player)
    {
        if (connection.HumanShared is not { } run || connection.HumanGizmo is not { } gizmo)
            return false;
        var view = gizmo.View;
        var selected = humans.FirstOrDefault(human => human.ObjectId == view.Selected);
        if (selected is null)
            return false;
        var self = connection.Service.SelfUserId;
        if (!HumanActorsHere.IsEditableBy(selected, self))
        {
            ImGui.TextUnformatted(connection.HumanLooks.NameOf(selected.AppearanceBundleId));
            ImGui.TextDisabled($"Owned by {HumanActorsHere.OwnerLabel(selected)}: read-only (only its owner can change it).");
            return true;
        }
        DrawProperties(run, gizmo, view, connected, selected, player, run.HostStatus.Find(selected.ObjectId));
        return true;
    }

    private void DrawProperties(HumanSharedActorRun run, HumanGizmoController gizmo, HumanGizmoView view, bool connected,
        HumanActorState human, PlayerPose? player, HumanHostObjectStatus? status)
    {
        ImGui.TextUnformatted("Human actor properties");
        using var id = ImRaii.PushId("human-" + human.ObjectId.Value.ToString("N"));
        ImGui.TextUnformatted("Gizmo:");
        ImGui.SameLine();
        if (ImGui.RadioButton("Move", view.Mode == FurnitureGizmoMode.Move))
            gizmo.SetMode(FurnitureGizmoMode.Move);
        ImGui.SameLine();
        if (ImGui.RadioButton("Rotate", view.Mode == FurnitureGizmoMode.Rotate))
            gizmo.SetMode(FurnitureGizmoMode.Rotate);
        ImGui.SameLine();
        ImGui.TextDisabled(view.Phase switch
        {
            HumanGizmoPhase.Dragging => "Dragging the gizmo; the human moves when you let go and the server answers.",
            HumanGizmoPhase.Saving => "Saving (waiting for the server)...",
            _ => status?.Kind == HumanHostStatusKind.Visible ? "Drag the gizmo in the world." : "The gizmo is shown once the human is visible here.",
        });
        if (view.Message is { } note)
            ImGui.TextColored(Waiting, note);

        var locked = !connected || !view.CanEdit || Volatile.Read(ref pending) > 0;
        if (draft.ObjectId != human.ObjectId)
            draftMessage = null;
        draft.Sync(human, locked);
        using var disabled = ImRaii.Disabled(locked);
        var position = draft.Position;
        float x = position.X, y = position.Y, z = position.Z, facing = draft.Facing;
        ImGui.TextUnformatted("Position");
        ScrubControls.Position("human-position", ref x, ref y, ref z, MathF.Min(ImGui.GetContentRegionAvail().X, 330f));
        ImGui.TextUnformatted("Facing (degrees)");
        ScrubControls.Facing("human", ref facing, 100f);
        if (!locked)
            draft.Edit(new Vector3(x, y, z), facing);
        if (ImGui.Button("Apply"))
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
                    draftMessage = "Nothing to apply.";
                    break;
                default:
                    draftMessage = result.Message;
                    break;
            }
        }
        ImGui.SameLine();
        using (ImRaii.Disabled(!draft.IsDirty))
        {
            if (ImGui.Button("Reset"))
            {
                draft.Reset();
                draftMessage = null;
            }
        }
        if (draftMessage is { } typed)
            ImGui.TextColored(Waiting, typed);
        if (player is not null)
        {
            // Position only: the facing is kept.
            if (ImGui.Button("Move to me") && !gizmo.Apply(human, player.Position, human.Yaw))
                draftMessage = gizmo.View.Message ?? "Another change is in progress; not moved.";
            ImGui.SameLine();
        }
        if (ImGui.Button("Delete"))
            Send(run.DeleteHumanAsync(human), "Deleted the human actor. Its look stays in your catalogue.");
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
#endif
