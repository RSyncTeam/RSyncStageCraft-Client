#if RSC_DEVELOPMENT
using RSyncStageCraft.Core.Actors.Humans;
using RSyncStageCraft.Core.Appearance;

namespace RSyncStageCraft.Adapters;

/// <summary>
/// SK-1 (Debug only), game thread, called by the baseline once at a phase-2
/// skeleton halt, before its cleanup and only after its ownership checks held.
/// In order: the actor's partials' file names (the same handles the summary
/// reads); the ownership checks again; one Penumbra resource-map call for the
/// actor and the player; the ownership checks again (a map read across a loss
/// is not used for the actor); then the player's own partials and summary
/// (R-6, as a capture reads them). Nothing is read from the actor after the
/// Penumbra call. Read only, memory only; the text is
/// <see cref="HumanSkeletonDiagnostic.Describe"/>'s.
/// </summary>
internal static class HumanSkeletonDiagnosticRead
{
    internal static string Read(HumanSkeletonDiagnosticTarget target, IReadOnlyList<string> stored, HumanActorNativeBackend backend,
        HumanActorPenumbraIpc penumbra)
    {
        ArgumentNullException.ThrowIfNull(target);
        ArgumentNullException.ThrowIfNull(stored);
        ArgumentNullException.ThrowIfNull(backend);
        ArgumentNullException.ThrowIfNull(penumbra);

        // 1. The actor, while the baseline's checks have just held.
        var actorFiles = Guarded(() => HumanPuppetNativeBackend.SkeletonFiles(target.Address));

        // 2. The player's index.
        var player = Guarded(() => backend.LocalPlayer);
        var playerIndex = player == 0 ? -1 : Guarded(() => backend.ReadFacts(player).GlobalIndex, -1);

        // 3. One Penumbra call for both, with the actor's ownership checked before and after it.
        IReadOnlyList<AppearanceResourceEntry>? actorMap = null;
        IReadOnlyList<AppearanceResourceEntry>? playerMap = null;
        string actorNote;
        string playerNote;
        if (target.OwnershipLost() is { } before)
        {
            actorNote = $"not read: ownership not held before the Penumbra call ({before})";
            playerNote = "not read";
        }
        else if (playerIndex < 0)
        {
            actorNote = "not read: no player index";
            playerNote = "not read: no player index";
        }
        else
        {
            var maps = Guarded(() => penumbra.ResourcePaths(target.GlobalIndex, playerIndex));
            if (target.OwnershipLost() is { } after)
                actorNote = $"not used: ownership not held after the Penumbra call ({after})";
            else
            {
                actorMap = maps?.First;
                actorNote = maps is null ? "not read: the call failed" : actorMap is null ? "not read: none or incomplete" : "read";
            }
            playerMap = maps?.Second;
            playerNote = maps is null ? "not read: the call failed" : playerMap is null ? "not read: none or incomplete" : "read";
        }

        // 4. The player's own partials and summary.
        var playerFiles = player == 0 ? null : Guarded(() => HumanPuppetNativeBackend.SkeletonFiles(player));
        var playerSummary = player == 0 ? null : Guarded<IReadOnlyList<string>?>(() =>
            HumanCatalogueSkeletonSummary.Normalize(HumanPuppetNativeBackend.SkeletonSummary(player, "player"), "player"));

        return HumanSkeletonDiagnostic.Describe(target.UpdatesSinceApply, stored, actorFiles, actorMap, actorNote, playerFiles, playerMap,
            playerNote, playerSummary);
    }

    /// <summary>One read; its failure is "not read", never an exception.</summary>
    private static T? Guarded<T>(Func<T?> read, T? otherwise = default)
    {
        try
        {
            return read();
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            return otherwise;
        }
    }
}
#endif
