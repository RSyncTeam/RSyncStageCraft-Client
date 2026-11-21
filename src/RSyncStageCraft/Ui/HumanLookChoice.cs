using RSyncStageCraft.Core.Actors.Humans;

namespace RSyncStageCraft.Ui;

/// <summary>
/// I1: the last classified catalogue rows and the look chosen
/// for Actors, shared by the Appearances and Actors tabs. UI state only: it
/// reads nothing and sends nothing. I1 r1: the rules (newest load wins,
/// ownership by the current signed-in id) are <see cref="HumanLookSelection"/>'s.
/// </summary>
internal sealed class HumanLookChoice : HumanLookSelection
{
}
