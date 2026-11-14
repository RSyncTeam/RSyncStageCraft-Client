#if RSC_DEVELOPMENT
using RSyncStageCraft.Ui;

namespace RSyncStageCraft.Tests;

public sealed class AppearanceDebugStateTests
{
    [Fact]
    public void StatusIsPublishedOnlyWhenThePanelRequestsItAndRequestsCoalesce()
    {
        var state = new AppearanceDebugState();
        Assert.False(state.TakeStatusRequest());
        state.RequestStatus();
        state.RequestStatus();
        Assert.True(state.TakeStatusRequest());
        Assert.False(state.TakeStatusRequest());
    }

    [Fact]
    public void TheFirstStopSurvivesHistoryRolloverAndLaterGenericRefusals()
    {
        var state = new AppearanceDebugState();
        const string first = "RSC HV-6 STOP at draw: no human draw object; deleted, slot empty yes.";
        state.Record(first);
        for (var i = 0; i < AppearanceDebugState.HistoryLimit + 5; i++) state.Record("event " + i);
        state.Record("RSC HV-6 shared human abcd1234 is not drawn: an earlier step stopped. Nothing was created.");
        var snapshot = state.Snapshot();
        Assert.Equal(AppearanceDebugState.HistoryLimit, snapshot.Lines.Count);
        Assert.DoesNotContain(snapshot.Lines, line => line.Text == first);
        Assert.Equal(first, snapshot.FirstStop?.Text);
        Assert.Contains(first, AppearanceDebugState.Report(snapshot, "SyncReady"));
    }

    [Fact]
    public void TheReportIncludesTheActualLatchedReasonEvenWithoutItsEarlierLog()
    {
        var state = new AppearanceDebugState();
        state.Publish("None", "not drawn: 1", null, "placement: the placement did not read back",
            false, false, false, true);
        var report = AppearanceDebugState.Report(state.Snapshot(), "SyncReady");
        Assert.Contains("Shared STOP: placement: the placement did not read back", report);
        Assert.Contains("Connection: SyncReady", report);
    }

    [Fact]
    public void SuccessfulStatusLinesDoNotOverwriteTheLastRefusal()
    {
        var state = new AppearanceDebugState();
        const string refusal = "RSC HV-6 shared human abcd1234 is not drawn: deformer differs. Nothing was created.";
        state.Record(refusal);
        state.Record("RSC HV-6 status: None, cleanup failures 0.");
        Assert.Equal(refusal, state.Snapshot().LastProblem);
        Assert.Null(state.Snapshot().FirstStop);
    }

    [Fact]
    public void CleanupFailureIsRetainedAsTheFirstStop()
    {
        var state = new AppearanceDebugState();
        state.Record("RSC HV-6 CLEANUP FAILURE: state left.");
        state.Record("RSC HV-6 STOP at cleanup: later failure.");
        Assert.Equal("RSC HV-6 CLEANUP FAILURE: state left.", state.Snapshot().FirstStop?.Text);
    }

    [Fact]
    public void ReportsNormalizeClientClockOffsetsToUtc()
    {
        var state = new AppearanceDebugState(() => new DateTimeOffset(2026, 11, 14, 15, 51, 51, TimeSpan.FromHours(-6)));
        state.Record("RSC HV-6 visible");
        var snapshot = state.Snapshot();
        Assert.Equal(TimeSpan.Zero, Assert.Single(snapshot.Lines).Time.Offset);
        Assert.Contains("2026-11-14T21:51:51.0000000+00:00", AppearanceDebugState.Report(snapshot, "SyncReady"));
    }

    [Fact]
    public void UiSnapshotsCannotMutateTheStoredCatalogueOrHistory()
    {
        var state = new AppearanceDebugState();
        var input = new[] { new AppearanceDebugEntry("Rsc Two", 2, false), new AppearanceDebugEntry("Rsc One", 8, true) };
        state.Catalogue(input);
        state.Record("first event");
        var snapshot = state.Snapshot();
        input[1] = new("changed source", 0, false);
        ((AppearanceDebugEntry[])snapshot.Entries)[0] = new("changed snapshot", 0, false);
        ((AppearanceDebugLine[])snapshot.Lines)[0] = new(DateTimeOffset.MinValue, "changed snapshot");
        var next = state.Snapshot();
        Assert.Equal("Rsc One", next.Entries[0].Label);
        Assert.Equal("first event", Assert.Single(next.Lines).Text);
    }
}
#endif
