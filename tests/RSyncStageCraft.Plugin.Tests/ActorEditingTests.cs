using RSyncStageCraft.Core.Furniture;
using RSyncStageCraft.Core.Protocol;
using RSyncStageCraft.Ui;
#if RSC_DEVELOPMENT
using RSyncStageCraft.Core.Actors.Humans;
#endif

namespace RSyncStageCraft.Tests;

/// <summary>
/// UI 2: the actor status dots (from the hosts' own per-object reports) and
/// the two-click delete's arming rules.
/// </summary>
public sealed class ActorEditingTests
{
    private static readonly RscObjectId First = new(new Guid("00000000-0000-0000-0000-0000000000a1"));
    private static readonly RscObjectId Second = new(new Guid("00000000-0000-0000-0000-0000000000a2"));
    private static readonly SceneLocation Here = new(132, null);
    private static readonly SceneLocation Elsewhere = new(133, null);

    private static FurnitureUnsupportedReport Report(LocalObjectReportKind kind, string reason) =>
        new(First, "4242", null, reason, 1, kind);

    [Fact]
    public void ANonHumansDotFollowsTheDrawnCheckTheReportAndTheSuppression()
    {
        Assert.Equal(new ActorDot(ActorDotKind.Visible, ActorStatusDots.VisibleReason), ActorStatusDots.ForNonHuman(true, null, null));
        Assert.Equal(new ActorDot(ActorDotKind.Loading, ActorStatusDots.LoadingReason), ActorStatusDots.ForNonHuman(false, null, null));
        Assert.Equal(new ActorDot(ActorDotKind.Loading, "retrying"),
            ActorStatusDots.ForNonHuman(false, Report(LocalObjectReportKind.Retrying, "retrying"), null));
        Assert.Equal(new ActorDot(ActorDotKind.NotVisible, "unsupported"),
            ActorStatusDots.ForNonHuman(false, Report(LocalObjectReportKind.NotSupported, "unsupported"), null));
        Assert.Equal(new ActorDot(ActorDotKind.NotVisible, "failed"),
            ActorStatusDots.ForNonHuman(false, Report(LocalObjectReportKind.Failed, "failed"), null));
        // Hidden by this client's suppression is red with its notice, even while drawn.
        Assert.Equal(new ActorDot(ActorDotKind.NotVisible, "hidden"), ActorStatusDots.ForNonHuman(true, null, "hidden"));
    }

    [Fact]
    public void TheReportIsFoundForItsOwnObjectOnly()
    {
        var reports = new[] { Report(LocalObjectReportKind.Failed, "failed") };
        Assert.Same(reports[0], ActorStatusDots.ReportFor(reports, First));
        Assert.Null(ActorStatusDots.ReportFor(reports, Second));
        Assert.Null(ActorStatusDots.ReportFor(null, First));
    }

#if RSC_DEVELOPMENT
    [Theory]
    [InlineData(HumanHostStatusKind.Visible, ActorDotKind.Visible)]
    [InlineData(HumanHostStatusKind.Waiting, ActorDotKind.Loading)]
    [InlineData(HumanHostStatusKind.Preparing, ActorDotKind.Loading)]
    [InlineData(HumanHostStatusKind.Confirming, ActorDotKind.Loading)]
    [InlineData(HumanHostStatusKind.Stopped, ActorDotKind.NotVisible)]
    [InlineData(HumanHostStatusKind.Removed, ActorDotKind.NotVisible)]
    public void AHumansDotFollowsTheHumanHostsStatusWithItsNotice(HumanHostStatusKind kind, ActorDotKind expected)
    {
        var status = new HumanHostObjectStatus(First, kind, "a reason");
        Assert.Equal(new ActorDot(expected, HumanHostStatus.Notice(status)), ActorStatusDots.ForHuman(status));
    }

    [Fact]
    public void AHumanWithoutAStatusIsLoading() =>
        Assert.Equal(new ActorDot(ActorDotKind.Loading, HumanHostStatus.Notice(null)), ActorStatusDots.ForHuman(null));
#endif

    [Fact]
    public void ConfirmDeleteStaysArmedOnlyForTheSameSelectionInTheSameScene()
    {
        var deletion = new ActorDeleteConfirmation();
        deletion.Arm(First, Here);
        deletion.Sync(First, Here);
        Assert.Equal(First, deletion.Armed);

        deletion.Sync(Second, Here);
        Assert.Null(deletion.Armed);

        deletion.Arm(First, Here);
        deletion.Sync(First, Elsewhere);
        Assert.Null(deletion.Armed);

        deletion.Arm(First, Here);
        deletion.Sync(null, Here);
        Assert.Null(deletion.Armed);

        deletion.Arm(First, Here);
        deletion.Disarm();
        Assert.Null(deletion.Armed);
    }
}
