using System.Numerics;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface.Utility.Raii;
using RSyncStageCraft.Adapters;
using RSyncStageCraft.Core.Furniture;
using RSyncStageCraft.Core.Protocol;

namespace RSyncStageCraft.Ui;

/// <summary>
/// Scene here: an overview of the shared objects at the player's
/// place, with who placed or owns each, and the one combined list of objects
/// not drawn on this client. Retry all scene objects is the existing action.
/// OC (design r2): two lists of five rows each, each scrolling on its own and
/// each with its own count: Actors (humans first, then non-humans) and
/// Furnishings &amp; lights. Selecting a row selects the object through the
/// <see cref="SelectionCoordinator"/>, which opens Object controls on it (its
/// editor and gizmo are there); below the lists this tab shows "Editing in
/// Object controls" with Bring to front, and Open in its tab still switches
/// to the object's own tab. A human row's Kind column carries the host's
/// compact stage text while the human is not visible.
/// </summary>
internal sealed class SceneHereTab
{
    private const float Row = 22f;
    private const float KindColumn = 260f;
    private const float OwnershipColumn = 350f;
    private static readonly Vector4 Waiting = new(0.95f, 0.8f, 0.35f, 1f);
    private static readonly Vector4 Bad = new(0.95f, 0.45f, 0.4f, 1f);

    private readonly PluginConnection connection;
    private readonly Func<ClientPlace?> location;
    private readonly MainWindowNavigation navigation;
    private readonly SelectionCoordinator selection;
    private readonly ListFollow actorsFollow = new();
    private readonly ListFollow furnishingsFollow = new();

    internal SceneHereTab(PluginConnection connection, Func<ClientPlace?> location, MainWindowNavigation navigation,
        SelectionCoordinator selection)
    {
        this.connection = connection;
        this.location = location;
        this.navigation = navigation;
        this.selection = selection;
    }

    internal const string ActorsTitle = "Actors";
    internal const string FurnishingsTitle = "Furnishings & lights";

    internal void Draw()
    {
        var here = location();
        ImGui.TextUnformatted(here is null
            ? "Scene here"
            : $"Scene here — {PlaceLabels.Full(here.Location.DescribeLines(here.Names))}");
        if (here?.Scene is not { } place)
        {
            ImGui.TextDisabled("Unknown location.");
        }
        else
        {
            var rows = SceneHere.Rows(
                connection.Runtime.DesiredLocalObjects(),
                place,
                connection.Service.SelfUserId,
                FurnitureName,
                ActorName,
                connection.Service.OwnerDisplayName);
            // I1: shared human actors, by the host's scene rule.
            rows = rows.Concat(SceneHere.HumanRows(
                Core.Actors.Humans.HumanActorsHere.In(connection.Runtime.HumanActors.Read(), place),
                connection.Service.SelfUserId,
                connection.HumanLooks.NameOf)).ToArray();
            // OC: a selection that is no longer here is dropped by the coordinator every frame, for every kind.
            var (actorRows, furnishingRows) = SceneHere.Split(rows);
            ImGui.Spacing();
            ImGui.TextUnformatted(ActorsTitle);
            ImGui.TextDisabled(SceneHere.ActorCounts(actorRows, ActorCapacityPolicy.ActiveMaximumActorsPerScene));
            DrawRows("##scene-here-actors", actorRows, actorsFollow);
            ImGui.Spacing();
            ImGui.TextUnformatted(FurnishingsTitle);
            ImGui.TextDisabled(SceneHere.FurnishingCounts(furnishingRows));
            DrawRows("##scene-here-furnishings", furnishingRows, furnishingsFollow);
            DrawEditor(rows);
        }
        DrawNotDrawn();
    }

    /// <summary>
    /// OC (3.4): the selected object's editor is in Object controls; this
    /// tab draws one line for it, and Open in its tab.
    /// </summary>
    private void DrawEditor(IReadOnlyList<SceneHereRow> rows)
    {
        var selected = selection.Selected;
        var row = rows.FirstOrDefault(candidate => candidate.ObjectId == selected);
        ImGui.Spacing();
        if (row is null)
        {
            if (!ObjectControlsPlaceholder.Draw(selection))
                ImGui.TextDisabled("Select an object above to edit it.");
            return;
        }
        ImGui.Separator();
        ObjectControlsPlaceholder.Draw(selection);
        ImGui.SameLine();
        if (ImGui.SmallButton(OpenInTabLabel))
            navigation.RequestSelect(row.Tab, row.ObjectId);
        if (ImGui.IsItemHovered())
            ImGui.SetTooltip("Shows this object in its own tab.");
    }

    internal const string OpenInTabLabel = "Open in its tab";

    /// <summary>One of Scene here's lists: five rows visible, scrolling beyond, the selection scrolled into view once.</summary>
    private void DrawRows(string listId, IReadOnlyList<SceneHereRow> rows, ListFollow follow)
    {
        if (rows.Count == 0)
            return;
        var pitch = Row + ImGui.GetStyle().ItemSpacing.Y;
        var height = Math.Min(rows.Count, ActorWindow.VisibleRows) * pitch + ImGui.GetStyle().WindowPadding.Y * 2;
        using var list = ImRaii.Child(listId, new Vector2(-1, height), true);
        if (!list.Success)
            return;
        var chosen = selection.Selected;
        var at = -1;
        for (var index = 0; index < rows.Count; index++)
        {
            if (rows[index].ObjectId == chosen)
            {
                at = index;
                break;
            }
        }
        if (follow.Due(selection.Changes, at, pitch, ImGui.GetScrollY(), height - ImGui.GetStyle().WindowPadding.Y * 2) is { } scroll)
            ImGui.SetScrollY(scroll);
        var status = connection.HumanShared?.HostStatus;
        VirtualList.Draw(rows.Count, Row, index =>
        {
            var row = rows[index];
            using var id = ImRaii.PushId(row.ObjectId.Value.ToString("N"));
            var isSelected = chosen == row.ObjectId;
            if (ImGui.Selectable($"{row.Name}##row", isSelected, ImGuiSelectableFlags.None, new Vector2(0, Row)))
                selection.Select(isSelected ? null : row.ObjectId);
            ImGui.SameLine(KindColumn);
            var stage = row.Kind == SceneHere.HumanKind && status is not null
                ? Core.Actors.Humans.HumanHostStatus.Short(status.Find(row.ObjectId))
                : null;
            ImGui.TextDisabled(SceneHere.KindText(row, stage));
            // A longer Kind (a human's stage text) pushes the Ownership column right instead of overlapping it.
            var kindEnd = ImGui.GetItemRectMax().X - ImGui.GetWindowPos().X + ImGui.GetStyle().ItemSpacing.X;
            ImGui.SameLine(MathF.Max(OwnershipColumn, kindEnd));
            ImGui.TextDisabled(row.Ownership);
        });
    }

    /// <summary>
    /// Furniture, lights and actors not drawn on this client, by kind
    /// (permanently unsupported, being retried, or failed after the retries).
    /// With a failed entry, Retry all scene objects starts a fresh attempt for
    /// everything at this place (the whole-domain reset a location change does).
    /// </summary>
    private void DrawNotDrawn()
    {
        var reports = connection.Objects.Unsupported;
        if (reports.Count == 0)
            return;
        ImGui.Spacing();
        ImGui.TextColored(Bad, $"Not drawn on this client ({reports.Count})");
        foreach (var report in reports)
        {
            var color = report.Kind == LocalObjectReportKind.Retrying ? Waiting : Bad;
            ImGui.TextColored(color, $"{SceneHere.ReportName(report, CreatureName)}:");
            ImGui.SameLine();
            ImGui.TextWrapped(report.Reason);
        }
        if (!SceneHere.OffersRetry(reports))
            return;
        using (ImRaii.Disabled(!connection.Gizmo.View.CanEdit))
        {
            if (ImGui.Button("Retry all scene objects"))
                connection.RetryAllSceneObjects();
        }
        if (ImGui.IsItemHovered(ImGuiHoveredFlags.AllowWhenDisabled))
            ImGui.SetTooltip(SceneHere.RetryTooltip);
    }

    private string FurnitureName(FurnitureState furniture) =>
        connection.Resolver.Catalog.Find(furniture.FurnitureIdentity).Row?.Name ?? furniture.FurnitureIdentity;

    private string ActorName(ActorState actor) =>
        connection.ActorCatalog.TryGet(actor.BNpcBaseId, out var entry) ? entry.DisplayName : $"Creature #{actor.BNpcBaseId}";

    private string? CreatureName(uint baseId) =>
        connection.ActorCatalog.TryGet(baseId, out var entry) ? entry.DisplayName : null;
}
