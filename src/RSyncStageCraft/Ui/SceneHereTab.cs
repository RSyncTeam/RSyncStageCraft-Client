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
/// UI 2: selecting a row selects the object here (the same gizmo selection
/// its own tab uses) and draws that tab's existing editor and gizmo below
/// the list, with the same ownership rules; Open in its tab still switches
/// to the object's own tab.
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
    private readonly FurnitureWindow furniture;
    private readonly ActorWindow actors;

    internal SceneHereTab(PluginConnection connection, Func<ClientPlace?> location, MainWindowNavigation navigation,
        FurnitureWindow furniture, ActorWindow actors)
    {
        this.connection = connection;
        this.location = location;
        this.navigation = navigation;
        this.furniture = furniture;
        this.actors = actors;
    }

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
#if RSC_DEVELOPMENT
            // I1: shared human actors, by the host's scene rule.
            rows = rows.Concat(SceneHere.HumanRows(
                Core.Actors.Humans.HumanActorsHere.In(connection.Runtime.HumanActors.Read(), place),
                connection.Service.SelfUserId,
                connection.HumanLooks.NameOf)).ToArray();
#endif
            ImGui.TextDisabled(SceneHere.Counts(rows, ActorCapacityPolicy.ActiveMaximumActorsPerScene));
            // A selection that is no longer here is dropped (the human's own rule runs in its editor).
            if (connection.Gizmo.View.Selected is { } chosen && rows.All(row => row.ObjectId != chosen))
                connection.Gizmo.Select(null);
            DrawRows(rows);
            DrawEditor(rows);
        }
        DrawNotDrawn();
    }

    /// <summary>The selected object, here or in Debug the selected human.</summary>
    private RscObjectId? Selected()
    {
#if RSC_DEVELOPMENT
        if (connection.HumanGizmo?.View.Selected is { } human)
            return human;
#endif
        return connection.Gizmo.View.Selected;
    }

    /// <summary>
    /// The same selection path as each tab's rows: the furniture and actor
    /// gizmo selection (a human is taken over by the human gizmo in its
    /// editor, as when Scene here opened the Actors tab).
    /// </summary>
    private void Select(RscObjectId? objectId)
    {
        connection.Gizmo.Select(objectId);
#if RSC_DEVELOPMENT
        connection.HumanGizmo?.Select(null);
#endif
    }

    /// <summary>UI 2: the selected object's existing editor, from its own tab, under the list.</summary>
    private void DrawEditor(IReadOnlyList<SceneHereRow> rows)
    {
        var selected = Selected();
        var row = rows.FirstOrDefault(candidate => candidate.ObjectId == selected);
        ImGui.Spacing();
        if (row is null)
        {
            ImGui.TextDisabled("Select an object above to edit it here.");
            return;
        }
        ImGui.Separator();
        if (ImGui.SmallButton(OpenInTabLabel))
            navigation.RequestSelect(row.Tab, row.ObjectId);
        if (ImGui.IsItemHovered())
            ImGui.SetTooltip("Shows this object in its own tab.");
        using var id = ImRaii.PushId("scene-here-editor");
        if (row.Tab == MainTab.FurnitureAndLights)
            furniture.DrawSelectedHere();
        else
            actors.DrawSelectedHere();
    }

    internal const string OpenInTabLabel = "Open in its tab";

    private void DrawRows(IReadOnlyList<SceneHereRow> rows)
    {
        if (rows.Count == 0)
            return;
        ImGui.Spacing();
        ImGui.TextUnformatted("Objects here");
        var height = Math.Min(rows.Count, 10) * (Row + ImGui.GetStyle().ItemSpacing.Y) +
            ImGui.GetStyle().WindowPadding.Y * 2;
        using var list = ImRaii.Child("##scene-here-objects", new Vector2(-1, height), true);
        if (!list.Success)
            return;
        VirtualList.Draw(rows.Count, Row, index =>
        {
            var row = rows[index];
            using var id = ImRaii.PushId(row.ObjectId.Value.ToString("N"));
            var isSelected = Selected() == row.ObjectId;
            if (ImGui.Selectable($"{row.Name}##row", isSelected, ImGuiSelectableFlags.None, new Vector2(0, Row)))
                Select(isSelected ? null : row.ObjectId);
            ImGui.SameLine(KindColumn);
            ImGui.TextDisabled(row.Kind);
            ImGui.SameLine(OwnershipColumn);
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
