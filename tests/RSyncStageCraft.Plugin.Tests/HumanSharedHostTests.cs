using RSyncStageCraft.Core.Actors.Humans;
using RSyncStageCraft.Core.Connection;
using RSyncStageCraft.Core.Furniture;
using RSyncStageCraft.Core.Location;
using RSyncStageCraft.Core.Protocol;
using RSyncStageCraft.Core.Receiver;

namespace RSyncStageCraft.Tests;

/// <summary>
/// C20 r1 (Codex findings F1 to F3): the production multi-human host,
/// <see cref="HumanSharedActorRun"/>, driven through its Tick, admission,
/// preparation queue, Leave, Retire, PrepareAsync, Shutdown and senders, with
/// fake ports in place of the native backend, the provider adapters, the
/// framework and the bundle download. The preparations are held by the test
/// and completed, failed or cancelled when it says. Assertions are on actual
/// object ids, game-object indices, Penumbra collections, Customize+
/// profiles, Glamourer states, submitted requests and hold handles.
/// Synthetic identities, fake providers and synthetic files only: no game, no
/// IPC, no network, no owner data.
/// </summary>
public sealed class HumanSharedHostTests : IDisposable
{
    private const string EntryState = "c3RhdGU=";
    private static readonly string Reference = CustomizeReferences.For(CustomizeReferences.TestPlayer());
    private static readonly HumanCatalogueProcess Game = new(4242, 638_000_000_000_000_000);
    private static readonly RscUserId Me = new("alice");
    private static readonly RscUserId Other = new("bob");
    private static readonly SceneLocation Place = new(128, null);
    private static readonly RscSceneId Scene = LocationScenes.SceneFor(Place)!.Value;

    private static readonly IReadOnlySet<string> Group =
        new HashSet<string>([FakeHumanActorPenumbra.Skeleton, FakeHumanActorPenumbra.Deformer], StringComparer.OrdinalIgnoreCase);

    private readonly List<string> folders = [];
    // The host's and the coordinator's log. Thread safe: the host's Actors-tab operations (and a preparation's
    // continuation) resume after ConfigureAwait(false) on the thread pool and log from there.
    private readonly LogRecorder lines = new();
    private readonly List<string> records = [];
    private readonly List<(object Request, TaskCompletionSource<ServerCommandResult> Reply)> sent = [];
    private readonly Dictionary<string, HumanCatalogueFixture> bundles = new(StringComparer.Ordinal);
    private readonly HostPorts ports;
    private readonly HumanRetentionCoordinator retention;
    private readonly HumanSharedActorRun host;
    private string? exit;
    private long version;

    public HumanSharedHostTests()
    {
        ports = new HostPorts(this);
        var root = NewFixture();
        retention = new HumanRetentionCoordinator(root.Root, Game, lines.Add, HumanSharedActorRun.LogPrefix)
        {
            MarkerWriter = (_, count) =>
            {
                records.Add("marker " + count);
                return true;
            },
            JournalWriter = (_, _, hashes) =>
            {
                records.Add("journal " + string.Join(",", hashes.Select(hash => hash[..8])));
                return true;
            },
            // A handle "detached" here stays open; the test process closes it.
            Detacher = _ => true,
        };
        var editor = new FurnitureEditor((request, _) =>
        {
            var reply = new TaskCompletionSource<ServerCommandResult>();
            sent.Add((request, reply));
            return reply.Task;
        });
        // The host test never reaches the transfer client or the blob cache: the bundle download is the ports'.
        var services = new HumanSharedServices(null!, null!, editor, () => Me, () => Place);
        host = new HumanSharedActorRun(ports, () => exit, () => new HumanCatalogueStore(root.Root), () => HumanCatalogueFixture.Versions, retention,
            services, lines.Add);
    }

    public void Dispose()
    {
        foreach (var folder in folders)
        {
            try
            {
                Directory.Delete(folder, recursive: true);
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                // A handle kept open on purpose keeps its file until the test process exits.
            }
        }
    }

    /// <summary>A synthetic catalogue entry with its own files; with <paramref name="profile"/>, the synthetic stored Customize+ profile.</summary>
    private HumanCatalogueFixture NewFixture(bool profile = false)
    {
        var fixture = HumanCatalogueFixture.Create(profile: profile ? ProfileSample.Read() : null);
        folders.Add(fixture.Folder);
        return fixture;
    }

    private static RscObjectId Id(int value) => new(new Guid($"00000000-0000-0000-0000-{value:D12}"));

    private static string Bundle(int value, bool profile) => value.ToString("x2").PadLeft(64, profile ? 'c' : 'b');

    /// <summary>
    /// A desired human: object <paramref name="id"/>, a look of bundle
    /// <paramref name="bundle"/> (its own synthetic files; with
    /// <paramref name="profile"/>, its stored Customize+ profile), here.
    /// </summary>
    private HumanActorState Human(int id, int bundle, int revision = 1, RscUserId? owner = null, bool profile = false)
    {
        var bundleId = Bundle(bundle, profile);
        if (!bundles.ContainsKey(bundleId))
            bundles[bundleId] = NewFixture(profile);
        return new HumanActorState(Id(id), new ObjectRevision(revision), owner ?? Me, Scene, bundleId, new Vector3State(id, 0, 0), 0f);
    }

    private HumanActorDesiredView View(IEnumerable<HumanActorState> humans) => new(null, ++version, humans.ToArray());

    /// <summary>One framework update of the host; every preparation it asked for is completed now when <paramref name="complete"/>.</summary>
    private void Tick(IReadOnlyList<HumanActorState> humans, bool complete = true)
    {
        host.Tick(View(humans));
        // Barrier: a preparation the host cancelled during this tick (honoured by the fake's token callback) has ended.
        ports.SettleEnded();
        Assert.True(ports.InFlight <= HumanSharedActorRun.PreparationSlots, $"{ports.InFlight} preparations in flight");
        Assert.True(host.Preparing <= HumanSharedActorRun.PreparationSlots, $"{host.Preparing} preparation slots in use");
        if (complete)
        {
            foreach (var pending in ports.Pending.Where(pending => !pending.Done).ToArray())
                ports.Complete(pending);
        }
    }

    /// <summary>Ticks until every human in <paramref name="humans"/> is visible; the ticks taken.</summary>
    private int UntilVisible(IReadOnlyList<HumanActorState> humans, int limit = 6000)
    {
        for (var tick = 1; tick <= limit; tick++)
        {
            Tick(humans);
            if (humans.All(human => host.HostStatus.Find(human.ObjectId)?.Kind == HumanHostStatusKind.Visible))
                return tick;
        }
        Assert.Fail("not every human became visible: " + string.Join(" | ", host.HostStatus.Objects) + " || " + string.Join(" | ", lines.TakeLast(20)));
        return limit;
    }

    private int Until(IReadOnlyList<HumanActorState> humans, Func<bool> done, int limit = 6000, bool complete = true)
    {
        for (var tick = 1; tick <= limit; tick++)
        {
            Tick(humans, complete);
            if (done())
                return tick;
        }
        Assert.Fail("not reached: " + string.Join(" | ", lines.TakeLast(20)));
        return limit;
    }

    /// <summary>The game-object index of each visible human's actor, by its object id (the fake scene's slots, in spawn order).</summary>
    private IReadOnlyList<int> Actors() => Enumerable.Range(200, 40).Where(ports.Scene.Exists).ToArray();

    /// <summary>RSC's temporary Customize+ profiles now: receipt to the identity (the actor's full name) it targets.</summary>
    private Dictionary<Guid, string> RscProfiles() => ports.CustomizePlus.Profiles.Where(pair => pair.Key != HostPorts.ForeignReceipt)
        .ToDictionary(pair => pair.Key, pair => pair.Value.Name);

    /// <summary>
    /// R1: before any cleanup, each actor at <paramref name="indices"/> carries
    /// its own stored profile under its own receipt, targeting its own full
    /// name (with <paramref name="profile"/>); otherwise none was applied
    /// (detach only). The receipts, by actor index.
    /// </summary>
    private Dictionary<int, Guid> ProfilesBefore(IReadOnlyList<int> indices, bool profile)
    {
        var profiles = RscProfiles();
        UnrelatedProfilesIntact();
        if (!profile)
        {
            Assert.Empty(profiles);
            Assert.DoesNotContain(ports.Scene.Calls, call => call.StartsWith("customize+ apply", StringComparison.Ordinal));
            return new Dictionary<int, Guid>();
        }
        Assert.Equal(indices.Count, profiles.Count);
        Assert.Equal(indices.Count, profiles.Keys.Distinct().Count());
        var byIndex = indices.ToDictionary(index => index, index => Assert.Single(profiles, pair => pair.Value == ports.Scene.At(index).Name).Key);
        Assert.Equal(indices.Count, byIndex.Values.Distinct().Count());
        Assert.All(indices, index => Assert.Contains($"customize+ apply {index}", ports.Scene.Calls));
        Assert.All(ports.CustomizePlus.Profiles.Where(pair => pair.Key != HostPorts.ForeignReceipt),
            pair => Assert.False(string.IsNullOrEmpty(pair.Value.Json)));
        return byIndex;
    }

    /// <summary>R1: another plugin's temporary profile and the owner's normal profiles are never touched.</summary>
    private void UnrelatedProfilesIntact()
    {
        Assert.Equal((HostPorts.ForeignTarget, "{}"), ports.CustomizePlus.Profiles[HostPorts.ForeignReceipt]);
        Assert.Equal(HostPorts.OwnerProfiles, ports.CustomizePlus.OwnerFingerprint);
    }

    private IEnumerable<HumanCatalogueHold> HoldsOf(RscObjectId id) => ports.Pending.Where(pending => pending.Id == id && pending.Ready is not null)
        .SelectMany(pending => pending.Ready!.Holds);

    // ---------------- F1: bounded preparation concurrency ----------------

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public void TwentyDesiredHumansArePreparedTwoAtATimeInAdmissionOrderAndAllBecomeVisible(bool sharedBundle, bool profile)
    {
        var humans = Enumerable.Range(1, 20).Select(id => Human(id, sharedBundle ? 1 : id, profile: profile)).Reverse().ToArray();

        // The first tick admits all twenty in object-id order and starts exactly two preparations.
        Tick(humans, complete: false);
        Assert.Equal([Id(1), Id(2)], ports.Pending.Select(pending => pending.Id));
        Assert.Equal(2, host.Preparing);
        Assert.Equal(20, host.Occupied);
        foreach (var id in Enumerable.Range(3, 18))
            Assert.Equal(new HumanHostObjectStatus(Id(id), HumanHostStatusKind.Waiting, HumanHostStatus.WaitingForPreparation), host.HostStatus.Find(Id(id)));
        Assert.Equal(HumanHostStatusKind.Preparing, host.HostStatus.Find(Id(1))!.Kind);

        UntilVisible(humans);

        // Every human was prepared once, in admission order, never more than two at once; nothing was refused or retried.
        Assert.Equal(Enumerable.Range(1, 20).Select(Id), ports.Pending.Select(pending => pending.Id));
        Assert.Equal(HumanSharedActorRun.PreparationSlots, ports.MaxInFlight);
        Assert.Equal(humans.OrderBy(human => human.ObjectId.Value).Select(human => human.AppearanceBundleId), ports.Pending.Select(pending => pending.Bundle));
        Assert.DoesNotContain(lines, line => line.Contains("is not drawn", StringComparison.Ordinal));
        // Twenty actors, each with its own collection, name, Glamourer state and holds.
        Assert.Equal(20, Actors().Count);
        Assert.Equal(20, ports.Penumbra.Live.Count);
        Assert.Equal(20, Actors().Select(index => ports.Penumbra.AssignedTo(index)).Distinct().Count());
        Assert.Equal(20, Actors().Select(index => ports.Scene.At(index).Name).Distinct(StringComparer.OrdinalIgnoreCase).Count());
        Assert.Equal(20, ports.Glamourer.States.Count);
        // R1: with a stored profile, twenty independent receipts, each targeting its own actor.
        ProfilesBefore(Actors(), profile);
        Assert.Equal(20 * HoldsOf(Id(1)).Count(), retention.Active);
        Assert.All(ports.Pending, pending => Assert.All(pending.Ready!.Holds, hold => Assert.True(hold.Stream.CanRead)));
        Assert.Equal(sharedBundle ? 1 : 20, ports.Pending.Select(pending => string.Join(",", pending.Ready!.Holds.Select(hold => hold.Hash))).Distinct().Count());
        Assert.Equal(20, host.Occupied);
        Assert.Equal(20, retention.Registered);
        Assert.Equal(0, host.Preparing);
    }

    [Fact]
    public void WaitingForASlotIsNeverAFailureAndHasNoDeadline()
    {
        var humans = Enumerable.Range(1, 5).Select(id => Human(id, id)).ToArray();
        for (var tick = 0; tick < 5000; tick++)
            Tick(humans, complete: false);
        Assert.Equal([Id(1), Id(2)], ports.Pending.Select(pending => pending.Id));
        Assert.Equal(5, host.Occupied);
        foreach (var id in new[] { 3, 4, 5 })
            Assert.Equal(new HumanHostObjectStatus(Id(id), HumanHostStatusKind.Waiting, HumanHostStatus.WaitingForPreparation), host.HostStatus.Find(Id(id)));
        Assert.DoesNotContain(lines, line => line.Contains("is not drawn", StringComparison.Ordinal));
        Assert.Empty(Actors());

        // A slot frees when its preparation ends, and the next admitted human, in order, takes it.
        ports.Complete(ports.Pending[1]);
        Tick(humans, complete: false);
        Assert.Equal([Id(1), Id(2), Id(3)], ports.Pending.Select(pending => pending.Id));
    }

    [Fact]
    public void AFailedPreparationIsRefusedForThatHumanAloneAndFreesItsSlot()
    {
        var humans = Enumerable.Range(1, 3).Select(id => Human(id, id)).ToArray();
        Tick(humans, complete: false);
        ports.Fail(ports.Pending[0], "the bundle could not be fetched (ServiceUnavailable)");
        Tick(humans, complete: false);
        Assert.Equal(HumanHostStatusKind.Waiting, host.HostStatus.Find(Id(1))!.Kind);
        Assert.Equal("the bundle could not be fetched (ServiceUnavailable)", host.HostStatus.Find(Id(1))!.Reason);
        // The next human takes the freed slot; the failure is not retried while it stays desired.
        Assert.Equal([Id(1), Id(2), Id(3)], ports.Pending.Select(pending => pending.Id));
        Until(humans, () => humans.Skip(1).All(human => host.HostStatus.Find(human.ObjectId)?.Kind == HumanHostStatusKind.Visible));
        Assert.Equal(3, ports.Pending.Count);
        Assert.Equal("the bundle could not be fetched (ServiceUnavailable)", host.HostStatus.Find(Id(1))!.Reason);
        Assert.Equal(2, Actors().Count);
    }

    [Fact]
    public void AHumanRemovedBeforeItsGrantIsNeverPreparedAndOneRemovedWhilePreparingKeepsItsSlotUntilItsTaskEnds()
    {
        var humans = Enumerable.Range(1, 5).Select(id => Human(id, id)).ToArray();
        Tick(humans, complete: false);
        Assert.Equal([Id(1), Id(2)], ports.Pending.Select(pending => pending.Id));

        // 4 leaves before its grant; 1 leaves while preparing, its fake fetch ignoring the cancellation for now.
        ports.HonourCancellation = false;
        var without = humans.Where(human => human.ObjectId != Id(4) && human.ObjectId != Id(1)).ToArray();
        Tick(without, complete: false);
        Assert.True(ports.Pending[0].Token.IsCancellationRequested);
        // The slot of the cancelled preparation is still in use: no third preparation started.
        Assert.Equal([Id(1), Id(2)], ports.Pending.Select(pending => pending.Id));
        Assert.Equal(2, host.Preparing);
        Assert.Equal(3, host.Occupied);

        // Its task ends (cancelled): the slot frees, and 3 takes it; 4 was never prepared, 5 follows.
        ports.Cancel(ports.Pending[0]);
        Tick(without, complete: false);
        Assert.Equal([Id(1), Id(2), Id(3)], ports.Pending.Select(pending => pending.Id));
        ports.HonourCancellation = true;
        UntilVisible(without);
        Assert.Equal([Id(1), Id(2), Id(3), Id(5)], ports.Pending.Select(pending => pending.Id));
        Assert.DoesNotContain(ports.Pending, pending => pending.Id == Id(4));
        Assert.Equal(3, Actors().Count);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void ALateResultOfARemovedHumanNeverReachesItsReadmission(bool lateReady)
    {
        var first = Human(1, 1);
        Tick([first], complete: false);
        var stale = ports.Pending[0];
        ports.HonourCancellation = false;
        Tick([], complete: false); // removed while preparing
        // Re-admitted (a later revision of the same object id): a new pipeline with its own preparation, in the second slot
        // (the stale task still holds the first).
        var again = first with { Revision = new ObjectRevision(2) };
        Tick([again], complete: false);
        Assert.Equal([Id(1), Id(1)], ports.Pending.Select(pending => pending.Id));
        Assert.Equal(2, host.Preparing);
        var replacement = ports.Pending[1];
        Assert.False(replacement.Token.IsCancellationRequested);

        // The stale result arrives: its holds are closed, nothing reaches the replacement.
        if (lateReady)
            ports.Complete(stale);
        else
            ports.Fail(stale, "the bundle could not be fetched (ServiceUnavailable)");
        if (lateReady)
            Assert.All(stale.Ready!.Holds, hold => Assert.False(hold.Stream.CanRead));
        Tick([again], complete: false);
        Assert.Equal(2, ports.Pending.Count);
        Assert.Equal(1, host.Preparing);
        Assert.Equal(HumanHostStatusKind.Preparing, host.HostStatus.Find(Id(1))!.Kind);
        Assert.DoesNotContain(lines, line => line.Contains("is not drawn", StringComparison.Ordinal));
        Assert.Empty(Actors());
        Assert.Equal(0, retention.Active);

        ports.HonourCancellation = true;
        UntilVisible([again]);
        Assert.Equal(replacement.Ready!.Holds.Count, retention.Active);
        Assert.All(replacement.Ready!.Holds, hold => Assert.True(hold.Stream.CanRead));
        if (lateReady)
            Assert.All(stale.Ready!.Holds, hold => Assert.False(hold.Stream.CanRead));
        Assert.Single(Actors());
    }

    // ---------------- F2: lifecycle ----------------

    [Theory]
    [InlineData(1, false, false)]
    [InlineData(2, false, false)]
    [InlineData(20, false, false)]
    [InlineData(1, true, false)]
    [InlineData(2, true, false)]
    [InlineData(20, true, false)]
    [InlineData(1, false, true)]
    [InlineData(2, false, true)]
    [InlineData(20, false, true)]
    [InlineData(1, true, true)]
    [InlineData(2, true, true)]
    [InlineData(20, true, true)]
    public void ADisconnectOrASceneExitReleasesEveryHumanAndEveryHold(int count, bool sceneExit, bool profile)
    {
        var humans = Enumerable.Range(1, count).Select(id => Human(id, id, profile: profile)).ToArray();
        UntilVisible(humans);
        var indices = Actors();
        Assert.Equal(count, indices.Count);
        var holds = ports.Pending.SelectMany(pending => pending.Ready!.Holds).ToArray();
        Assert.All(holds, hold => Assert.True(hold.Stream.CanRead));
        var receipts = ProfilesBefore(indices, profile);

        if (sceneExit)
            exit = "GPose is active";
        // A disconnect ends the session: no human is desired any more.
        var after = sceneExit ? humans : [];
        Until(after, () => Actors().Count == 0 && host.Occupied == 0);

        Assert.All(indices, index => Assert.Contains($"delete {index}", ports.Scene.Calls));
        Assert.Empty(ports.Penumbra.Live);
        // R1: every receipt RSC applied was deleted; the unrelated profiles are untouched.
        Assert.All(receipts.Values, receipt => Assert.False(ports.CustomizePlus.Profiles.ContainsKey(receipt)));
        Assert.Empty(RscProfiles());
        UnrelatedProfilesIntact();
        Assert.All(ports.Glamourer.States.Values, state => Assert.True(state.Reverted));
        Assert.All(holds, hold => Assert.False(hold.Stream.CanRead));
        Assert.Equal((0, 0, 0), (retention.Active, retention.Retained, retention.Registered));
        Assert.Empty(records);
        Assert.Null(host.StopReason);
        if (sceneExit)
        {
            Assert.All(humans, human => Assert.Equal(new HumanHostObjectStatus(human.ObjectId, HumanHostStatusKind.Removed, "GPose is active"),
                host.HostStatus.Find(human.ObjectId)));
            // The scene rule ends: every human is admitted and prepared again, in order.
            exit = null;
            UntilVisible(humans);
            Assert.Equal(Enumerable.Range(1, count).Concat(Enumerable.Range(1, count)).Select(Id), ports.Pending.Select(pending => pending.Id));
            Assert.Equal(count, Actors().Count);
        }
        else
        {
            Assert.Empty(host.HostStatus.Objects);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void AnUnloadThatRunsOutOfTimeOnASlowProviderCallLeavesThePipelinesNotReachedAsResidueWithTheirHoldsRetained(bool profile)
    {
        var humans = Enumerable.Range(1, 3).Select(id => Human(id, id, profile: profile)).ToArray();
        UntilVisible(humans);
        var indices = Actors();
        var receipts = ProfilesBefore(indices, profile);
        var before = ports.CustomizePlus.Profiles.ToDictionary(pair => pair.Key, pair => pair.Value);
        var elapsed = TimeSpan.Zero;
        var reverts = 0;
        // The first revert is a synchronous provider call that takes six seconds: it is not interrupted.
        ports.Glamourer.DuringRevert = () =>
        {
            if (reverts++ == 0)
                elapsed += TimeSpan.FromSeconds(6);
        };
        host.Shutdown(() => TimeSpan.FromSeconds(5) - elapsed);

        // The first pipeline (object id order) finished its whole unload, its slow call included.
        Assert.Equal(1, reverts);
        Assert.False(ports.Scene.Exists(indices[0]));
        Assert.All(HoldsOf(Id(1)), hold => Assert.False(hold.Stream.CanRead));
        // The other two were not reached: their actors are residue, their holds retained, listed and left open.
        Assert.True(ports.Scene.Exists(indices[1]) && ports.Scene.Exists(indices[2]));
        // R1: the reached actor's receipt was deleted; the unreached actors' profiles stay exactly as applied.
        if (profile)
        {
            Assert.False(ports.CustomizePlus.Profiles.ContainsKey(receipts[indices[0]]));
            foreach (var index in indices.Skip(1))
            {
                Assert.Equal(before[receipts[index]], ports.CustomizePlus.Profiles[receipts[index]]);
                Assert.Equal(ports.Scene.At(index).Name, ports.CustomizePlus.Profiles[receipts[index]].Name);
            }
            Assert.Equal(2, RscProfiles().Count);
        }
        else
        {
            Assert.Empty(RscProfiles());
        }
        UnrelatedProfilesIntact();
        Assert.Contains(lines, line => line.Contains("unload: 2 of 3 shared human(s) not reached within the bound", StringComparison.Ordinal));
        Assert.Contains(lines, line => line.Contains("CLEANUP FAILURE", StringComparison.Ordinal));
        var kept = HoldsOf(Id(2)).Concat(HoldsOf(Id(3))).ToArray();
        Assert.All(kept, hold => Assert.True(hold.Stream.CanRead));
        Assert.Equal(kept.Select(hold => hold.Hash).Distinct().Order(StringComparer.Ordinal), retention.Listed);
        Assert.True(retention.Detached);
        Assert.Equal("marker " + kept.Length, records[0]);
        Assert.Equal("journal " + string.Join(",", retention.Listed.Select(hash => hash[..8])), records[1]);
        Assert.Contains(lines, line => line.Contains($"unload: {kept.Length} held file(s) of 2 human pipeline(s) detached", StringComparison.Ordinal));
        // Nothing runs after the unload.
        var calls = ports.Scene.Calls.Count;
        host.Tick(View(humans));
        Assert.Equal(calls, ports.Scene.Calls.Count);
    }

    [Theory]
    [InlineData(1, false)]
    [InlineData(2, false)]
    [InlineData(20, false)]
    [InlineData(1, true)]
    [InlineData(2, true)]
    [InlineData(20, true)]
    public void AnUnloadWithinTheBoundReleasesEveryPipelineAndKeepsNoRecord(int count, bool profile)
    {
        // R2: the production Shutdown path, separate from a disconnect or a scene exit.
        var humans = Enumerable.Range(1, count).Select(id => Human(id, id, profile: profile)).ToArray();
        UntilVisible(humans);
        var indices = Actors();
        var holds = ports.Pending.SelectMany(pending => pending.Ready!.Holds).ToArray();
        var collections = indices.Select(index => ports.Penumbra.AssignedTo(index)).ToArray();
        // Before: every actor, its own collection, its own receipt and its holds exist.
        Assert.Equal(count, indices.Count);
        Assert.Equal(count, ports.Penumbra.Live.Count);
        Assert.All(collections, collection => Assert.Contains(collection!.Value, ports.Penumbra.Live));
        Assert.Equal(count, collections.Distinct().Count());
        var receipts = ProfilesBefore(indices, profile);
        Assert.NotEmpty(holds);
        Assert.All(holds, hold => Assert.True(hold.Stream.CanRead));
        Assert.Equal(holds.Length, retention.Active);
        Assert.Equal(count, retention.Registered);

        host.Shutdown(() => TimeSpan.FromSeconds(5));

        // After: no actor, collection, receipt or hold is left, and no retention record was written.
        Assert.Empty(Actors());
        Assert.All(indices, index => Assert.Contains($"delete {index}", ports.Scene.Calls));
        Assert.Empty(ports.Penumbra.Live);
        Assert.All(receipts.Values, receipt => Assert.False(ports.CustomizePlus.Profiles.ContainsKey(receipt)));
        Assert.Empty(RscProfiles());
        UnrelatedProfilesIntact();
        Assert.All(ports.Glamourer.States.Values, state => Assert.True(state.Reverted));
        Assert.All(holds, hold => Assert.False(hold.Stream.CanRead));
        Assert.Equal((0, 0, 0), (retention.Active, retention.Retained, retention.Registered));
        Assert.Empty(records);
        Assert.DoesNotContain(lines, line => line.Contains("CLEANUP FAILURE", StringComparison.Ordinal) ||
            line.Contains("not reached within the bound", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void AnUncertainCleanupBesideASuccessfulOneRetainsOnlyItsOwnHoldsKeepsItsPlaceAndBlocksNewHumans(bool profile)
    {
        var humans = new[] { Human(1, 1, profile: profile), Human(2, 2, profile: profile) };
        UntilVisible(humans);
        var indices = Actors();
        var receipts = ProfilesBefore(indices, profile);
        var holdsA = HoldsOf(Id(1)).ToArray();
        var holdsB = HoldsOf(Id(2)).ToArray();

        // Human 1's slot changes hands: its actor is lost (not deleted, unresolved), its holds are retained.
        ports.Scene.Replace(indices[0]);
        Until(humans, () => retention.Retained > 0);
        Assert.Equal(holdsA.Length, retention.Retained);
        Assert.Equal(holdsA.Select(hold => hold.Hash).Distinct().Order(StringComparer.Ordinal), retention.Listed);
        Assert.All(holdsA, hold => Assert.True(hold.Stream.CanRead));
        Assert.Equal("Someone Else", ports.Scene.At(indices[0]).Name);
        // Its unresolved object keeps its place; human 2 continues, visible and untouched.
        Assert.Equal(2, host.Occupied);
        Assert.Equal(HumanHostStatusKind.Visible, host.HostStatus.Find(Id(2))!.Kind);
        Assert.All(holdsB, hold => Assert.True(hold.Stream.CanRead));
        // R1: human 2's profile is untouched by human 1's loss.
        if (profile)
            Assert.Equal(ports.Scene.At(indices[1]).Name, ports.CustomizePlus.Profiles[receipts[indices[1]]].Name);
        UnrelatedProfilesIntact();
        var profilesBeforeRemoval = RscProfiles();

        // A third human is not admitted: no preparation is started for it.
        var three = humans.Append(Human(3, 3)).ToArray();
        for (var tick = 0; tick < 20; tick++)
            Tick(three);
        Assert.DoesNotContain(ports.Pending, pending => pending.Id == Id(3));
        Assert.NotNull(host.HostStatus.PlaceBlock);
        Assert.Equal(HumanHostStatusKind.Waiting, host.HostStatus.Find(Id(3))!.Kind);

        // Human 2 is removed normally: only its own holds close; the journal keeps human 1's hashes.
        var listed = retention.Listed;
        Until([humans[0], three[2]], () => !ports.Scene.Exists(indices[1]));
        Assert.All(holdsB, hold => Assert.False(hold.Stream.CanRead));
        Assert.All(holdsA, hold => Assert.True(hold.Stream.CanRead));
        // R1: exactly human 2's receipt was deleted; whatever else RSC held is unchanged, and the unrelated profiles too.
        var expected = profilesBeforeRemoval.Where(pair => !profile || pair.Key != receipts[indices[1]]).ToDictionary(pair => pair.Key, pair => pair.Value);
        Assert.Equal(expected, RscProfiles());
        if (profile)
            Assert.False(ports.CustomizePlus.Profiles.ContainsKey(receipts[indices[1]]));
        UnrelatedProfilesIntact();
        Assert.Equal(listed, retention.Listed);
        Assert.Equal(1, host.Occupied);
        Assert.Equal(1, retention.Registered);
    }

    [Fact]
    public async Task TheActorsTabsDeleteAndMoveReachOnlyTheSelectedObjectAndEachCompletionNamesItsOwn()
    {
        var humans = new[] { Human(1, 1), Human(2, 2), Human(3, 3, owner: Other) };
        UntilVisible(humans);
        var states = ports.Glamourer.States.ToDictionary(pair => pair.Key, pair => pair.Value.LockKey);

        var delete = host.DeleteHumanAsync(humans[1]);
        var move = host.SendTransformAsync(humans[0], new System.Numerics.Vector3(4, 0, 2), 1f);
        Assert.Equal(2, sent.Count);
        var deleted = Assert.IsType<DeleteObjectRequest>(sent[0].Request);
        Assert.Equal((Id(2), new ObjectRevision(1)), (deleted.ObjectId, deleted.BaseRevision));
        var moved = Assert.IsType<UpdateObjectRequest>(sent[1].Request);
        Assert.Equal((Id(1), new ObjectRevision(1)), (moved.ObjectId, moved.BaseRevision));

        // The completions arrive in the other order; each is reported for its own object, and neither changes a drawn human.
        sent[1].Reply.SetResult(Completed(ObjectMutationCompletionKind.Update));
        sent[0].Reply.SetResult(Completed(ObjectMutationCompletionKind.Delete));
        // The host's operations resume after ConfigureAwait(false) on the thread pool: await the operations themselves
        // (bounded). A fault rethrows here with its own type; a pending operation fails at the bound.
        await Task.WhenAll(delete, move).WaitAsync(TimeSpan.FromSeconds(30));
        Assert.True(delete.IsCompletedSuccessfully && move.IsCompletedSuccessfully);
        Assert.True((await delete).Completed && (await move).Completed);
        var short1 = Id(1).Value.ToString("N")[..8];
        var short2 = Id(2).Value.ToString("N")[..8];
        Assert.Contains(HumanSharedActorRun.LogPrefix + $"move (Actors): shared human {short1} done.", lines);
        Assert.Contains(HumanSharedActorRun.LogPrefix + $"remove (Actors): shared human {short2} done.", lines);
        for (var tick = 0; tick < 10; tick++)
            Tick(humans);
        Assert.Equal(3, Actors().Count);
        Assert.Equal(states, ports.Glamourer.States.ToDictionary(pair => pair.Key, pair => pair.Value.LockKey));
        Assert.All(humans, human => Assert.Equal(HumanHostStatusKind.Visible, host.HostStatus.Find(human.ObjectId)!.Kind));

        // The server's echo of the move (a later revision of object 1) moves object 1 alone.
        var placements = Actors().ToDictionary(index => index, index => ports.Scene.At(index).Position);
        var echo = humans[0] with { Revision = new ObjectRevision(2), Position = new Vector3State(4, 0, 2), Yaw = 1f };
        var next = new[] { echo, humans[1], humans[2] };
        Until(next, () => Actors().Any(index => ports.Scene.At(index).Position != placements[index]), limit: 50);
        Assert.Single(Actors(), index => ports.Scene.At(index).Position != placements[index]);

        // The console step acts only on an unambiguous object: with two own humans here it sends nothing.
        host.Step(HumanSharedCommand.RemoveVerb);
        Assert.Equal(2, sent.Count);
        Assert.Contains(lines, line => line.Contains("you have 2 shared humans in this scene; choose one in the Actors tab. Nothing was sent.", StringComparison.Ordinal));
    }

    private static ServerCommandResult Completed(ObjectMutationCompletionKind kind) =>
        new(ServerCommandStatus.Completed, new ObjectMutationCompletion(Guid.NewGuid(), kind, false, new ServerSequence(2), null, null));

    // ---------------- F3: bounded bookkeeping under churn ----------------

    [Fact]
    public void FiftyAdmissionsInTurnLeaveNoRegisteredSetBehindAndTakeNothingAfterRetirement()
    {
        for (var round = 1; round <= 50; round++)
        {
            var human = Human(round, 1);
            UntilVisible([human]);
            Assert.Equal(1, retention.Registered);
            Until([], () => Actors().Count == 0 && retention.Registered == 0);
            Assert.Equal((0, 0), (retention.Active, retention.Retained));
        }
        Assert.Equal(50, ports.Pending.Count);
        Assert.Empty(retention.Listed);
        Assert.Empty(records);
        Assert.Equal(0, host.Occupied);
    }

    // ---------------- the fake ports ----------------

    /// <summary>Fakes for the native backend and the providers, inline framework work, and preparations the test completes.</summary>
    private sealed class HostPorts : IHumanSharedHostPorts
    {
        private readonly HumanSharedHostTests test;

        public HostPorts(HumanSharedHostTests test)
        {
            this.test = test;
            Scene = new FakeHumanActorScene();
            Scene.Player.World = 9000;
            Penumbra = new FakeHumanActorPenumbra(Scene);
            Glamourer = new FakeHumanActorGlamourer(Scene) { StateJson = Reference };
            CustomizePlus = new FakeHumanActorCustomizePlus(Scene) { OwnerFingerprint = OwnerProfiles };
            // R1: another plugin's temporary profile on another identity, which RSC must never touch.
            CustomizePlus.Profiles[ForeignReceipt] = (ForeignTarget, "{}");
            for (var index = 200; index < 260; index++)
            {
                Penumbra.Parents[index] = index;
                CustomizePlus.Parents[index] = index;
            }
        }

        /// <summary>R1: another plugin's temporary profile, by its receipt and target.</summary>
        public static readonly Guid ForeignReceipt = new("33333333-3333-3333-3333-333333333333");
        public const string ForeignTarget = "Another Plugins Target";

        /// <summary>R1: the owner's normal Customize+ profiles, as the fake's fingerprint of them.</summary>
        public const string OwnerProfiles = "active 3:none; list 1:abc";

        public FakeHumanActorScene Scene { get; }
        public FakeHumanActorPenumbra Penumbra { get; }
        public FakeHumanActorGlamourer Glamourer { get; }
        public FakeHumanActorCustomizePlus CustomizePlus { get; }
        public FakeHumanActorWorldSource Worlds { get; } = new();
        public List<PendingPreparation> Pending { get; } = [];
        public int InFlight { get; private set; }
        public int MaxInFlight { get; private set; }

        /// <summary>False: a cancelled fetch does not end until the test ends it (a request already on the wire).</summary>
        public bool HonourCancellation { get; set; } = true;

        IHumanActorBackend IHumanSharedHostPorts.Backend => Scene;
        IHumanActorPenumbra IHumanSharedHostPorts.Penumbra => Penumbra;
        IHumanActorGlamourer IHumanSharedHostPorts.Glamourer => Glamourer;
        IHumanActorCustomizePlus IHumanSharedHostPorts.CustomizePlus => CustomizePlus;
        public IHumanActorWorldSource World => Worlds;
        public bool OnFrameworkThread => true;

        public Task RunOnFramework(Action action)
        {
            action();
            return Task.CompletedTask;
        }

        /// <summary>
        /// The host's background start of a preparation. Its PrepareAsync calls <see cref="PrepareAsync"/> before its
        /// first await, so the preparation just added is this task's; the task is kept as that preparation's barrier.
        /// </summary>
        public void Background(Func<Task> work)
        {
            var before = Pending.Count;
            var task = work();
            Assert.Equal(before + 1, Pending.Count);
            Pending[^1].Host = task;
        }

        /// <summary>
        /// The completion barrier. The host awaits the preparation with ConfigureAwait(false), so under the test
        /// runner's synchronization context its continuation (the result published to its own pipeline, or a stale
        /// result's holds closed, then its slot freed) runs on the thread pool, not inline in SetResult. This waits
        /// for that task to end and requires it to end normally: a task still pending at the bound, or a faulted one,
        /// fails the test with its own message. It is a wait for one known event, never a sleep or a retry.
        /// </summary>
        private static void Settled(PendingPreparation pending)
        {
            var host = pending.Host ?? throw new InvalidOperationException("the preparation has no host task");
            Assert.True(((IAsyncResult)host).AsyncWaitHandle.WaitOne(Barrier), "the host's preparation task did not end within the bound");
            Assert.True(host.IsCompletedSuccessfully, $"the host's preparation task ended {host.Status}: {host.Exception?.GetBaseException().GetType().Name}");
        }

        private static readonly TimeSpan Barrier = TimeSpan.FromSeconds(30);

        /// <summary>The barrier for every preparation already ended (by the test or by a cancellation callback).</summary>
        public void SettleEnded()
        {
            foreach (var pending in Pending.Where(pending => pending.Done).ToArray())
                Settled(pending);
        }

        public HumanCatalogueSpawnRead? ReadNow() => test.bundles.Values.First().Current();

        public Task<(HumanCatalogueSpawnReady? Ready, string? Refusal)> PrepareAsync(HumanActorState target, HumanCatalogueSpawnRead read,
            Action<string> say, CancellationToken cancellationToken)
        {
            var pending = new PendingPreparation(target.ObjectId, target.AppearanceBundleId, cancellationToken);
            Pending.Add(pending);
            InFlight++;
            MaxInFlight = Math.Max(MaxInFlight, InFlight);
            cancellationToken.Register(() =>
            {
                if (HonourCancellation)
                    CancelNow(pending);
            });
            return pending.Reply.Task;
        }

        public HumanActorSpawnPlan Plan(HumanCatalogueSpawnReady ready, HumanActorPlacement placement, HumanCustomizePlusPayload? profile,
            Func<HumanCatalogueSpawnRead?> readNow, CancellationToken cancellationToken) =>
            new(1, 1, 0, 1, Group, _ => null, _ => null, new HumanGlamourerPayload(EntryState, 0x06, Reference), true, false, null, _ => 0x7000, profile,
                placement, NonBaseSkeletonDifference: _ => false);

        public HumanCatalogueSpawnReady Complete(PendingPreparation pending)
        {
            var fixture = test.bundles[pending.Bundle];
            var (ready, refusal) = HumanCatalogueSpawnPreparation.PrepareAsync(HumanCatalogueFixture.Label, false, new HumanCatalogueStore(fixture.Root),
                fixture.Current(), default).GetAwaiter().GetResult();
            Assert.True(ready is not null, refusal);
            pending.Ready = ready;
            End(pending);
            pending.Reply.SetResult((ready, null));
            Settled(pending);
            return ready!;
        }

        public void Fail(PendingPreparation pending, string refusal)
        {
            End(pending);
            pending.Reply.SetResult((null, refusal));
            Settled(pending);
        }

        /// <summary>The test ends a preparation as cancelled, then waits for the host's task to end (its slot freed).</summary>
        public void Cancel(PendingPreparation pending)
        {
            if (!CancelNow(pending))
                return;
            Settled(pending);
        }

        /// <summary>
        /// A cancellation honoured from the token's callback. That callback runs inside the host's own cancel (the
        /// game thread, during Tick), so it never waits there: the Tick helper's barrier (<see cref="SettleEnded"/>)
        /// waits for the task once the host's tick has returned.
        /// </summary>
        private bool CancelNow(PendingPreparation pending)
        {
            if (pending.Done)
                return false;
            End(pending);
            pending.Reply.TrySetCanceled(pending.Token);
            return true;
        }

        private void End(PendingPreparation pending)
        {
            Assert.False(pending.Done);
            pending.Done = true;
            InFlight--;
        }
    }

    /// <summary>
    /// A thread-safe log recorder: each append is taken under one lock, and every read (enumeration) is of a
    /// snapshot copied under that lock, so no entry is lost to concurrent appends and no read sees a torn list.
    /// </summary>
    private sealed class LogRecorder : IEnumerable<string>
    {
        private readonly object gate = new();
        private readonly List<string> entries = [];

        public void Add(string line)
        {
            lock (gate)
                entries.Add(line);
        }

        public IEnumerator<string> GetEnumerator()
        {
            string[] snapshot;
            lock (gate)
                snapshot = [.. entries];
            return ((IEnumerable<string>)snapshot).GetEnumerator();
        }

        System.Collections.IEnumerator System.Collections.IEnumerable.GetEnumerator() => GetEnumerator();
    }

    private sealed class PendingPreparation(RscObjectId id, string bundle, CancellationToken token)
    {
        public RscObjectId Id { get; } = id;
        public string Bundle { get; } = bundle;
        public CancellationToken Token { get; } = token;
        public TaskCompletionSource<(HumanCatalogueSpawnReady? Ready, string? Refusal)> Reply { get; } = new();
        public HumanCatalogueSpawnReady? Ready { get; set; }
        public bool Done { get; set; }

        /// <summary>The host's PrepareAsync task for this preparation (the completion barrier).</summary>
        public Task? Host { get; set; }
    }
}
