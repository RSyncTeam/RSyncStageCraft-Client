using RSyncStageCraft.Core.Actors.Humans;
using RSyncStageCraft.Core.Protocol;

namespace RSyncStageCraft.Tests;

/// <summary>
/// C20 (design r2, 4.5): the multi-human host's admission in object-id order
/// against the one client ledger, the lasting blocks, and the per-pipeline
/// status. Plain values only.
/// </summary>
public sealed class HumanSharedAdmissionTests
{
    private static RscObjectId Id(int value) => new(new Guid($"00000000-0000-0000-0000-{value:D12}"));

    private static RscObjectId[] Ids(int count, int from = 1) => Enumerable.Range(from, count).Select(Id).ToArray();

    private static readonly HashSet<RscObjectId> None = [];

    [Fact]
    public void TwentyHumansAreAdmittedInObjectIdOrderAndTheTwentyFirstWaits()
    {
        var desired = Ids(21).OrderByDescending(id => id.Value).ToArray();
        var plan = HumanSharedAdmission.Decide(desired, None, None, null, creaturePlaces: 0, humanPlaces: 0);
        Assert.Equal(Ids(20), plan.Admit);
        Assert.Equal(new Dictionary<RscObjectId, string> { [Id(21)] = HumanCoexistence.SceneFull }, plan.Waiting);
        Assert.Empty(plan.Refuse);
    }

    [Theory]
    [InlineData(0, 20)]
    [InlineData(10, 10)]
    [InlineData(19, 1)]
    [InlineData(20, 0)]
    public void AnyMixFillsTheTwentyPlacesAndNoMore(int creatures, int admitted)
    {
        var plan = HumanSharedAdmission.Decide(Ids(25), None, None, null, creatures, humanPlaces: 0);
        Assert.Equal(Ids(admitted), plan.Admit);
        Assert.Equal(25 - admitted, plan.Waiting.Count);
        Assert.All(plan.Waiting.Values, why => Assert.Equal(HumanCoexistence.SceneFull, why));
    }

    [Fact]
    public void FollowedAndRefusedHumansAreNotConsideredAndKeepTheirPlaces()
    {
        // Five already followed hold five places; one refused is skipped; the rest are admitted in order up to the limit.
        var followed = Ids(5).ToHashSet();
        var refused = new HashSet<RscObjectId> { Id(6) };
        var plan = HumanSharedAdmission.Decide(Ids(30), followed, refused, null, creaturePlaces: 0, humanPlaces: 5);
        Assert.Equal(Ids(15, from: 7), plan.Admit);
        Assert.Equal(Ids(9, from: 22), plan.Waiting.Keys.OrderBy(id => id.Value));
        Assert.DoesNotContain(Id(6), plan.Waiting.Keys);
    }

    [Fact]
    public void UnresolvedPlacesStayReservedAndNoLaterHumanJumpsAhead()
    {
        // 18 places taken (creatures and unresolved human objects): two more humans fit, in object-id order.
        var plan = HumanSharedAdmission.Decide([Id(3), Id(1), Id(2)], None, None, null, creaturePlaces: 15, humanPlaces: 3);
        Assert.Equal([Id(1), Id(2)], plan.Admit);
        Assert.Equal([Id(3)], plan.Waiting.Keys);
        // An unusable count waits.
        Assert.Empty(HumanSharedAdmission.Decide([Id(1)], None, None, null, creaturePlaces: -1, humanPlaces: 0).Admit);
    }

    [Fact]
    public void AHumanBeingRedrawnTakesItsPlaceBackBeforeAWaitingHumanWithALowerId()
    {
        // Protocol 8: 19 places held (creatures and followed humans); human 9 left for a new weapon setting and human 2,
        // shared later, waits. The one free place is 9's: it is taken back first, and 2 keeps waiting.
        var redrawing = new HashSet<RscObjectId> { Id(9) };
        var plan = HumanSharedAdmission.Decide([Id(9), Id(2)], None, None, null, creaturePlaces: 6, humanPlaces: 13, redrawing);
        Assert.Equal([Id(9)], plan.Admit);
        Assert.Equal([Id(2)], plan.Waiting.Keys);
        // Without a redraw, object-id order is unchanged.
        Assert.Equal([Id(2)], HumanSharedAdmission.Decide([Id(9), Id(2)], None, None, null, creaturePlaces: 6, humanPlaces: 13).Admit);
        // A redraw never exceeds the limit: with no free place it waits too.
        var full = HumanSharedAdmission.Decide([Id(9), Id(2)], None, None, null, creaturePlaces: 6, humanPlaces: 14, redrawing);
        Assert.Empty(full.Admit);
        Assert.Equal(2, full.Waiting.Count);
        // A block refuses a redraw like any new human.
        Assert.Equal([Id(9)], HumanSharedAdmission.Decide([Id(9)], None, None, "blocked", 0, 0, redrawing).Refuse.Keys);
    }

    [Fact]
    public void ALastingBlockRefusesEveryNewHumanAndLeavesTheFollowedOnesAlone()
    {
        const string held = "3 hold(s) are retained after an unconfirmed cleanup; no new shared human until unload";
        var followed = new HashSet<RscObjectId> { Id(1) };
        var plan = HumanSharedAdmission.Decide(Ids(4), followed, None, held, creaturePlaces: 0, humanPlaces: 1);
        Assert.Empty(plan.Admit);
        Assert.Empty(plan.Waiting);
        Assert.Equal(Ids(3, from: 2), plan.Refuse.Keys.OrderBy(id => id.Value));
        Assert.All(plan.Refuse.Values, why => Assert.Equal(held, why));
    }

    [Fact]
    public void EachPipelineReportsItsOwnStatusAndAStopOnlyForItsOwnHuman()
    {
        var pipelines = new Dictionary<RscObjectId, HumanPipelineStatus>
        {
            [Id(1)] = new(true, HumanActorPhase.Visible, null),
            [Id(2)] = new(true, HumanActorPhase.Settling, "phase 2: the skeleton differs"),
            [Id(3)] = new(false, HumanActorPhase.None, null),
            [Id(4)] = new(true, HumanActorPhase.Dressing, null),
        };
        var waiting = new Dictionary<RscObjectId, string> { [Id(6)] = HumanCoexistence.SceneFull };
        var refused = new Dictionary<RscObjectId, string> { [Id(5)] = HumanHostStatus.StoppedPrefix + "glamourer: the state did not read back" };
        var snapshot = HumanHostStatus.Build(new HumanHostStatusInputs(Ids(7), null, null, null, false, HumanActorPhase.None, refused,
            new Dictionary<RscObjectId, string>(), null, false, Pipelines: pipelines, Waiting: waiting));
        Assert.Equal(HumanHostStatusKind.Visible, snapshot.Find(Id(1))!.Kind);
        Assert.Equal(new HumanHostObjectStatus(Id(2), HumanHostStatusKind.Stopped, "phase 2: the skeleton differs"), snapshot.Find(Id(2)));
        Assert.Equal(HumanHostStatusKind.Preparing, snapshot.Find(Id(3))!.Kind);
        Assert.Equal(HumanHostStatusKind.Confirming, snapshot.Find(Id(4))!.Kind);
        Assert.Equal(new HumanHostObjectStatus(Id(5), HumanHostStatusKind.Stopped, "glamourer: the state did not read back"), snapshot.Find(Id(5)));
        Assert.Equal(new HumanHostObjectStatus(Id(6), HumanHostStatusKind.Waiting, HumanCoexistence.SceneFull), snapshot.Find(Id(6)));
        Assert.Equal(new HumanHostObjectStatus(Id(7), HumanHostStatusKind.Waiting, HumanHostStatus.AboutToPrepare), snapshot.Find(Id(7)));
        // No other human is described as waiting behind the first.
        Assert.DoesNotContain(snapshot.Objects, status => status.Reason == HumanHostStatus.AnotherFirst);
    }

    [Fact]
    public void AScenesExitReportsTheDrawnHumansRemovedAndTheRestWaiting()
    {
        var removed = new Dictionary<RscObjectId, string> { [Id(1)] = "GPose is active" };
        var snapshot = HumanHostStatus.Build(new HumanHostStatusInputs(Ids(2), "GPose is active", null, null, false, HumanActorPhase.None,
            new Dictionary<RscObjectId, string>(), removed, null, false, Pipelines: new Dictionary<RscObjectId, HumanPipelineStatus>()));
        Assert.Equal(HumanHostStatusKind.Removed, snapshot.Find(Id(1))!.Kind);
        Assert.Equal(new HumanHostObjectStatus(Id(2), HumanHostStatusKind.Waiting, "GPose is active"), snapshot.Find(Id(2)));
    }
}
