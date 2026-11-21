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
        state.Publish("not drawn: 1", "placement: the placement did not read back", false, false, true);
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

    [Fact]
    public void EachSaveGetsItsOwnNonZeroTicketAndOnlyTheLastOutcomeIsKept()
    {
        // T-1: the UI matches an outcome to its own save by the ticket; another save's outcome carries another ticket.
        var state = new AppearanceDebugState();
        var first = state.NextSaveTicket();
        var second = state.NextSaveTicket();
        Assert.NotEqual(0, first);
        Assert.NotEqual(first, second);
        Assert.Null(state.Snapshot().LastSave);
        state.SaveEnded(first, true, "abcd1234", "Saved \"A\" (abcd1234) on this PC.");
        Assert.Equal(new AppearanceSaveOutcome(first, true, "abcd1234", "Saved \"A\" (abcd1234) on this PC."), state.Snapshot().LastSave);
        state.SaveEnded(second, false, "ignored", "RSC HV-5 capture refused: x. No entry was written.");
        var last = state.Snapshot().LastSave;
        Assert.Equal(second, last?.Ticket);
        Assert.False(last?.Saved);
        // A refused save names no saved look.
        Assert.Null(last?.ShortId);
    }

    [Fact]
    public void AStepThatIsNotAUiSaveReportsNoOutcome()
    {
        var state = new AppearanceDebugState();
        state.SaveEnded(0, true, "abcd1234", "Saved.");
        Assert.Null(state.Snapshot().LastSave);
    }

    [Fact]
    public void TheStoreUseIsKeptFromTheLastListingThatReportedIt()
    {
        // T-1: Settings, Storage shows the saved looks' use from the last listing; nothing is read from disk to show it.
        var state = new AppearanceDebugState();
        Assert.Null(state.Snapshot().Usage);
        state.Catalogue([new AppearanceDebugEntry("Rsc One", 8, true, "abcd1234")], new AppearanceCatalogueUsage(1000, 2000));
        state.Catalogue([new AppearanceDebugEntry("Rsc One", 8, true, "abcd1234")]);
        Assert.Equal(new AppearanceCatalogueUsage(1000, 2000), state.Snapshot().Usage);
        state.Catalogue([], new AppearanceCatalogueUsage(0, 2000));
        Assert.Equal(new AppearanceCatalogueUsage(0, 2000), state.Snapshot().Usage);
    }
}
