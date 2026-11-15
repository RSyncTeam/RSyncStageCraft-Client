#if RSC_DEVELOPMENT
using RSyncStageCraft.Core.Appearance;
using RSyncStageCraft.Core.Connection;
using RSyncStageCraft.Core.Location;
using RSyncStageCraft.Core.Protocol;
using RSyncStageCraft.Core.Receiver;

namespace RSyncStageCraft.Core.Actors.Humans;

// I1 (Debug only): what the Actors tab needs to list, place and describe
// shared human actors. Plain values only: nothing here reads the game, a
// provider or the network, and nothing changes the human host's sequence.

/// <summary>
/// I1: the client-side coexistence checks. They only save a request and
/// show a reason; the server's serialized refusals are authoritative.
/// Coexistence: one human may share a scene with creatures, furniture and
/// lights; humans and creatures together hold at most
/// <see cref="ActorCapacityPolicy.ActiveMaximumActorsPerScene"/> places.
/// </summary>
public static class HumanCoexistence
{
    public const string HumanAlreadyHere = "A human actor is already in this scene (at most 1 per scene).";

    /// <summary>The existing actor-limit text, for a scene whose actor places are all taken.</summary>
    public const string SceneFull = ActorLocalObjectHost.LimitReason;

    /// <summary>Why a human place is refused here before anything is sent; null when it may be sent.</summary>
    public static string? HumanPlaceRefusal(int humansHere, int creaturesHere)
    {
        if (humansHere >= HumanActorLimits.MaximumHumansPerScene)
            return HumanAlreadyHere;
        return Full(humansHere, creaturesHere) ? SceneFull : null;
    }

    /// <summary>
    /// Why a creature place is refused here before anything is sent; null when
    /// the existing rules decide. Only a scene holding a human is checked, so
    /// a scene of creatures alone behaves as before.
    /// </summary>
    public static string? CreaturePlaceRefusal(int humansHere, int creaturesHere) =>
        humansHere > 0 && Full(humansHere, creaturesHere) ? SceneFull : null;

    /// <summary>
    /// Coexistence (C1 r2): how the shared human host tracks its one human.
    /// <see cref="Pending"/>: followed but not yet spawned (fetching or
    /// preparing, its allocation pending). <see cref="Started"/>: spawned; after
    /// a successful spawn its actor is represented only by the baseline, live or
    /// as unresolved evidence, never by the tracking record itself. (A spawn that
    /// fails inside creation clears the record in the same tick; see L-C4.)
    /// </summary>
    public enum HumanTracking
    {
        None,
        Pending,
        Started,
    }

    /// <summary>Coexistence (C1 r2): the tracking state of the host's followed human.</summary>
    public static HumanTracking TrackingOf(bool followed, bool started) =>
        !followed ? HumanTracking.None : started ? HumanTracking.Started : HumanTracking.Pending;

    /// <summary>
    /// Coexistence: the actor places a shared human host holds now. One while
    /// a human's allocation is pending (followed but not yet spawned, or
    /// prepared) or the baseline holds it in any phase; plus one for each human
    /// object whose native occupancy is unresolved (<paramref name="unresolved"/>:
    /// the baseline's unconfirmed deletions and residue, the existing
    /// actor-deletion evidence). Those are never cleared before unload, so their
    /// places stay reserved. A spawned human's tracking record adds no place of
    /// its own, so an actor that fails while still tracked is counted once, by
    /// its evidence, before and after the record is cleared. A confirmed
    /// deletion frees the place.
    /// </summary>
    public static int HumanPlaces(HumanTracking tracking, bool prepared, int baselineLive, int unresolved = 0) =>
        (tracking == HumanTracking.Pending || prepared || baselineLive != 0 ? 1 : 0) +
        Math.Clamp(unresolved, 0, ActorCapacityPolicy.ActiveMaximumActorsPerScene);

    /// <summary>
    /// Coexistence: whether the human host's places dropped, so a creature
    /// refused for the limit may be tried again. Only an actual drop is: an
    /// unconfirmed deletion keeps its place and announces nothing.
    /// </summary>
    public static bool PlacesFreed(int before, int now) => now < before;

    /// <summary>
    /// Coexistence: whether the desired human is checked against the shared
    /// limit now. Only one not yet followed is; a followed, prepared or drawn
    /// human keeps its place and is never re-checked (admission, not occupancy).
    /// </summary>
    public static bool NeedsAdmission(bool hasTarget, bool followed) => hasTarget && !followed;

    /// <summary>
    /// Coexistence: why a new human waits, given the creature host's current
    /// places (its owned actors plus its unresolved objects, the same count it
    /// admits against) and the human host's own unresolved objects; null when
    /// a place is free. An unusable count waits.
    /// </summary>
    public static string? HumanAdmissionRefusal(int creaturePlaces, int humanUnresolved = 0) =>
        creaturePlaces < 0 || humanUnresolved < 0 ||
        (long)creaturePlaces + humanUnresolved >= ActorCapacityPolicy.ActiveMaximumActorsPerScene ? SceneFull : null;

    private static bool Full(int humansHere, int creaturesHere) =>
        (long)Math.Max(0, humansHere) + Math.Max(0, creaturesHere) >= ActorCapacityPolicy.ActiveMaximumActorsPerScene;
}

/// <summary>I1: the shared humans of one scene, and who may edit them.</summary>
public static class HumanActorsHere
{
    /// <summary>The desired humans in the scene of <paramref name="here"/>, in object-id order (the host's own scene rule); none when the place is unknown.</summary>
    public static IReadOnlyList<HumanActorState> In(HumanActorDesiredView desired, SceneLocation? here)
    {
        ArgumentNullException.ThrowIfNull(desired);
        if (here is not { IsValid: true } place || LocationScenes.SceneFor(place) is not { } scene)
            return [];
        return desired.Humans.Where(human => human.SceneId == scene).OrderBy(human => human.ObjectId.Value).ToArray();
    }

    /// <summary>Editable strictly by stable id: only the owner.</summary>
    public static bool IsEditableBy(HumanActorState human, RscUserId? self) =>
        self is { } me && me.IsValid && human.OwnerId == me;

    /// <summary>The owner's label: always the stable id (S2: humans get no name annotation, so no display name is looked up).</summary>
    public static string OwnerLabel(HumanActorState human)
    {
        ArgumentNullException.ThrowIfNull(human);
        return human.OwnerId.Value;
    }
}

/// <summary>I1: what the human host reports for one desired human of the current scene.</summary>
public enum HumanHostStatusKind
{
    /// <summary>Not being drawn yet, with the host's reason.</summary>
    Waiting,
    /// <summary>Fetching and checking the look; nothing is created yet.</summary>
    Preparing,
    /// <summary>Spawned and being confirmed, hidden.</summary>
    Confirming,
    Visible,
    /// <summary>The host latched a STOP for it.</summary>
    Stopped,
    /// <summary>It was drawn and the host's per-tick scene check removed it.</summary>
    Removed,
}

public sealed record HumanHostObjectStatus(RscObjectId ObjectId, HumanHostStatusKind Kind, string? Reason);

/// <summary>
/// I1: one immutable observation of the human host, published whole by the
/// host on its tick and read by the UI (never a native or provider read).
/// </summary>
public sealed record HumanHostStatusSnapshot(
    IReadOnlyList<HumanHostObjectStatus> Objects,
    string? PlaceBlock = null,
    IReadOnlyList<string>? LooksHere = null)
{
    public static readonly HumanHostStatusSnapshot Empty = new([]);

    /// <summary>
    /// I1 r1: the bundle ids the current scene's desired humans name, as the
    /// host saw them on its tick (ordinal order, no duplicates).
    /// </summary>
    public IReadOnlyList<string> Looks => LooksHere ?? [];

    public HumanHostObjectStatus? Find(RscObjectId objectId) => Objects.FirstOrDefault(status => status.ObjectId == objectId);

    /// <summary>I1 r1: true when a human in the current scene names <paramref name="bundleId"/>.</summary>
    public bool UsedHere(ContentHash bundleId) => Looks.Contains(bundleId.Value, StringComparer.OrdinalIgnoreCase);

    public bool Same(HumanHostStatusSnapshot other) =>
        other is not null && Objects.SequenceEqual(other.Objects) && PlaceBlock == other.PlaceBlock && Looks.SequenceEqual(other.Looks);
}

/// <summary>
/// I1: the host's existing state at the end of one tick, as values. Every
/// member is state the host already keeps; nothing is read for it.
/// </summary>
public sealed record HumanHostStatusInputs(
    IReadOnlyList<RscObjectId> DesiredHere,
    string? SceneExit,
    RscObjectId? Target,
    RscObjectId? Followed,
    bool FollowedStarted,
    HumanActorPhase Phase,
    IReadOnlyDictionary<RscObjectId, string> Refused,
    IReadOnlyDictionary<RscObjectId, string> Removed,
    string? Stop,
    bool CleanupPending,
    string? LoadRefusal = null,
    int RetainedHolds = 0,
    IReadOnlyList<string>? BundlesHere = null);

/// <summary>
/// I1 r1: the host's lasting conditions under which no human can be drawn on
/// this client (a load-time journal refusal, a latched STOP, retained holds).
/// While one holds, a human place is refused before anything is sent, with
/// the cached reason and that condition's own lifetime.
/// </summary>
public static class HumanPlaceGuard
{
    public const string AfterLoadRefusal = "No human actor can be placed: this client's human host refused at load";
    public const string AfterStop = "No human actor can be placed: this client's human host is stopped";
    public const string WhileHeld = "No human actor can be placed: hold(s) are retained after an unconfirmed cleanup on this client";
    public const string NothingSent = "Nothing was sent.";
    // Each condition's own lifetime (review r1, finding 2): a load refusal says its own; a STOP lasts until unload;
    // retained holds last until unload and then refuse the next load in this game process.
    public const string LoadRefusalTail = NothingSent + " The reason above says how long it lasts; copy the test report.";
    public const string StopTail = NothingSent + " It stays so until the plugin is unloaded; copy the test report.";
    public const string HeldTail = NothingSent + " It stays so until the plugin is unloaded, and the next load in this game process is refused too; copy the test report.";

    /// <summary>The reason, from the host's own state; null when none of the three holds.</summary>
    public static string? Reason(string? loadRefusal, string? stop, int retainedHolds)
    {
        if (loadRefusal is { Length: > 0 })
            return $"{AfterLoadRefusal} ({loadRefusal.TrimEnd('.')}). {LoadRefusalTail}";
        if (stop is { Length: > 0 })
            return $"{AfterStop} ({stop.TrimEnd('.')}). {StopTail}";
        return retainedHolds > 0 ? $"{WhileHeld} ({retainedHolds}). {HeldTail}" : null;
    }

    /// <summary>
    /// The block for a place now: the load refusal (fixed for the host's
    /// life) first, otherwise the last published snapshot's cached reason.
    /// </summary>
    public static string? Block(string? loadRefusal, HumanHostStatusSnapshot? status) =>
        Reason(loadRefusal, null, 0) ?? status?.PlaceBlock;

    /// <summary>The result of a place refused here: never sent.</summary>
    public static ServerCommandResult Refused(string block) => new(ServerCommandStatus.Invalid, Detail: block);

    /// <summary>
    /// One human place: with a block, <paramref name="create"/> is never
    /// called and nothing is sent; otherwise the one create is sent.
    /// </summary>
    public static async Task<ServerCommandResult> PlaceAsync(string? block, Func<Task<ServerCommandResult>> create)
    {
        ArgumentNullException.ThrowIfNull(create);
        return block is { } reason ? Refused(reason) : await create().ConfigureAwait(false);
    }
}

/// <summary>I1: the host's status, per desired human of the current scene, and its notice.</summary>
public static class HumanHostStatus
{
    public const string StoppedPrefix = "stopped at ";
    public const string AnotherFirst = "another shared human in this scene is drawn first";
    public const string CleanupFinishing = "the previous shared human's cleanup is finishing";
    public const string AboutToPrepare = "it is about to be prepared";
    public const string NoStatus = "Waiting for this client's human host status.";
    public const string HostUnavailable = "Human actors are not drawn on this client: the human host is unavailable.";

    public static HumanHostStatusSnapshot Build(HumanHostStatusInputs inputs)
    {
        ArgumentNullException.ThrowIfNull(inputs);
        var objects = new List<HumanHostObjectStatus>(inputs.DesiredHere.Count);
        foreach (var id in inputs.DesiredHere)
            objects.Add(Of(inputs, id));
        return new(objects.ToArray(), HumanPlaceGuard.Reason(inputs.LoadRefusal, inputs.Stop, inputs.RetainedHolds),
            (inputs.BundlesHere ?? []).Distinct(StringComparer.OrdinalIgnoreCase).Order(StringComparer.Ordinal).ToArray());
    }

    private static HumanHostObjectStatus Of(HumanHostStatusInputs inputs, RscObjectId id)
    {
        if (inputs.Followed == id)
        {
            // A STOP latched on the drawn human is reported at once, before the host's next tick ends it.
            if (inputs.FollowedStarted && inputs.Stop is { } latched)
                return new(id, HumanHostStatusKind.Stopped, latched);
            if (!inputs.FollowedStarted)
                return new(id, HumanHostStatusKind.Preparing, null);
            return new(id, inputs.Phase == HumanActorPhase.Visible ? HumanHostStatusKind.Visible : HumanHostStatusKind.Confirming, null);
        }
        if (inputs.Refused.TryGetValue(id, out var refusal))
            return refusal.StartsWith(StoppedPrefix, StringComparison.Ordinal)
                ? new(id, HumanHostStatusKind.Stopped, inputs.Stop ?? refusal[StoppedPrefix.Length..])
                : new(id, HumanHostStatusKind.Waiting, refusal);
        if (inputs.SceneExit is { } exit)
            return inputs.Removed.TryGetValue(id, out var removed)
                ? new(id, HumanHostStatusKind.Removed, removed)
                : new(id, HumanHostStatusKind.Waiting, exit);
        if (inputs.Target != id)
            return new(id, HumanHostStatusKind.Waiting, AnotherFirst);
        return new(id, HumanHostStatusKind.Waiting, inputs.CleanupPending ? CleanupFinishing : AboutToPrepare);
    }

    /// <summary>
    /// The notice on a human row: what the host reported, and nothing else. A
    /// human absent from the snapshot is waiting for the host's status; it is
    /// never shown as not drawn on that account alone.
    /// </summary>
    public static string Notice(HumanHostObjectStatus? status) => status is null ? NoStatus : status.Kind switch
    {
        HumanHostStatusKind.Waiting => $"Waiting: {Trim(status.Reason) ?? "no reason reported"}.",
        HumanHostStatusKind.Preparing => "Preparing: fetching and checking the look (nothing is drawn yet).",
        HumanHostStatusKind.Confirming => "Spawning and confirming (hidden until every check holds).",
        HumanHostStatusKind.Visible => "Visible on this client.",
        HumanHostStatusKind.Stopped => $"Stopped: {Trim(status.Reason) ?? "a STOP was latched"}. Nothing is retried until unload; copy the test report.",
        HumanHostStatusKind.Removed => $"Removed by this client's scene check: {Trim(status.Reason) ?? "no reason reported"}.",
        _ => NoStatus,
    };

    private static string? Trim(string? text) => text is { Length: > 0 } ? text.TrimEnd('.') : null;
}
#endif
