#if RSC_DEVELOPMENT
using RSyncStageCraft.Core.Actors.Humans;
using RSyncStageCraft.Core.Appearance;

namespace RSyncStageCraft.Ui;

/// <summary>
/// I1 (Debug only): the last classified catalogue rows and the look chosen
/// for Actors, shared by the Appearances and Actors tabs. UI state only: it
/// reads nothing and sends nothing.
/// </summary>
internal sealed class HumanLookChoice
{
    private readonly object gate = new();
    private IReadOnlyList<HumanLookRow> rows = [];
    private ContentHash? chosen;

    internal IReadOnlyList<HumanLookRow> Rows
    {
        get
        {
            lock (gate)
                return rows;
        }
    }

    /// <summary>The chosen look while it is still an own, published human look in the last rows; otherwise null.</summary>
    internal HumanLookRow? Chosen
    {
        get
        {
            lock (gate)
                return chosen is { } id ? rows.FirstOrDefault(row => row.Bundle.BundleId == id && row.CanUseInActors) : null;
        }
    }

    internal void Update(IReadOnlyList<HumanLookRow> latest)
    {
        ArgumentNullException.ThrowIfNull(latest);
        lock (gate)
            rows = latest.ToArray();
    }

    internal void Choose(ContentHash? bundleId)
    {
        lock (gate)
            chosen = bundleId;
    }

    /// <summary>The row's display name: its catalogue name, or "(unnamed)" and the start of its id.</summary>
    internal static string Name(HumanLookRow row) =>
        row.Bundle.Name.Length > 0 ? row.Bundle.Name : "(unnamed) " + row.Bundle.BundleId.Value[..12];

    /// <summary>A human row's name in Actors: the look's name when this client knows it, otherwise the bundle's short id.</summary>
    internal string NameOf(string bundleId)
    {
        lock (gate)
        {
            var row = rows.FirstOrDefault(candidate => candidate.Bundle.BundleId.Value == bundleId);
            return row is not null ? Name(row) : "Human look " + (bundleId.Length >= 8 ? bundleId[..8] : bundleId);
        }
    }
}
#endif
