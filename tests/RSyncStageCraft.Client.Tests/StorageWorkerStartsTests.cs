using RSyncStageCraft.Core.Storage;

namespace RSyncStageCraft.Tests;

/// <summary>
/// Live data root (design r6, section 4, step 6; Codex's review of 57aab98):
/// a deferred worker start is never dropped. It runs once its task has ended
/// and no switch runs, or it is superseded by a later switch or the unload.
/// </summary>
public sealed class StorageWorkerStartsTests
{
    [Fact]
    public void AStartWhoseTaskEndsWhileASwitchRunsRunsWhenThatSwitchEnds()
    {
        // The case the review found: the switch's own handoff leaves the start pending, and the old worker ends before the
        // switch has cleared its flag. The start is kept, not skipped.
        var starts = new StorageWorkerStarts();
        Assert.True(starts.TryBeginSwitch(out var tookPending));
        Assert.False(tookPending);
        var oldWorker = new TaskCompletionSource();
        var started = 0;
        var entry = new Entry();
        starts.StartWhenEnded(oldWorker.Task, () => started++, entry);

        oldWorker.SetResult();
        Assert.True(entry.Disposed);
        Assert.Equal(0, started);
        Assert.True(starts.HasPending);

        starts.EndSwitch(committed: true, tookPending, running: null, start: () => Assert.Fail("not armed again"));
        Assert.Equal(1, started);
        Assert.False(starts.HasPending);
    }

    [Fact]
    public void ARefusedLaterSwitchArmsTheStartItTookAgain()
    {
        // A to B: B's start waits for A's worker. C begins (and takes it), then is refused: B's worker still starts once
        // A's worker has ended.
        var starts = new StorageWorkerStarts();
        var aWorker = new TaskCompletionSource();
        var bStarted = 0;
        starts.StartWhenEnded(aWorker.Task, () => bStarted++, entry: null);
        Assert.True(starts.TryBeginSwitch(out var tookPending));
        Assert.True(tookPending);
        Assert.False(starts.HasPending);

        var current = 0;
        starts.EndSwitch(committed: false, tookPending, aWorker.Task, () => current++);
        Assert.Equal(0, current);
        aWorker.SetResult();
        Assert.Equal(1, current);
        // The superseded original never runs.
        Assert.Equal(0, bStarted);
    }

    [Fact]
    public void ACommittedLaterSwitchSupersedesTheStartItTook()
    {
        var starts = new StorageWorkerStarts();
        var aWorker = new TaskCompletionSource();
        var bStarted = 0;
        starts.StartWhenEnded(aWorker.Task, () => bStarted++, entry: null);
        Assert.True(starts.TryBeginSwitch(out var tookPending));
        starts.EndSwitch(committed: true, tookPending, aWorker.Task, () => Assert.Fail("not armed again"));
        aWorker.SetResult();
        Assert.Equal(0, bStarted);
    }

    [Fact]
    public void OnlyOneSwitchRunsAndTheUnloadSupersedesAPendingStart()
    {
        var starts = new StorageWorkerStarts();
        Assert.True(starts.TryBeginSwitch(out var first));
        Assert.False(starts.TryBeginSwitch(out _));
        starts.EndSwitch(committed: false, first, null, () => { });
        Assert.False(starts.Switching);

        var worker = new TaskCompletionSource();
        var started = 0;
        var entry = new Entry();
        starts.StartWhenEnded(worker.Task, () => started++, entry);
        starts.Close();
        worker.SetResult();
        // The gate entry is still released; the start is not run.
        Assert.True(entry.Disposed);
        Assert.Equal(0, started);
        Assert.False(starts.TryBeginSwitch(out _));
    }

    [Fact]
    public void AStartWhoseTaskEndedRunsAtOnceWhenNoSwitchRuns()
    {
        var starts = new StorageWorkerStarts();
        var started = 0;
        starts.StartWhenEnded(Task.CompletedTask, () => started++, entry: null);
        Assert.Equal(1, started);
        Assert.False(starts.HasPending);
    }

    [Fact]
    public async Task RacingEndsAndSwitchesNeverDropTheStart()
    {
        // The task ends on another thread while a switch begins and ends: the start runs exactly once in every round.
        for (var round = 0; round < 200; round++)
        {
            var starts = new StorageWorkerStarts();
            Assert.True(starts.TryBeginSwitch(out _));
            var worker = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var started = 0;
            starts.StartWhenEnded(worker.Task, () => Interlocked.Increment(ref started), entry: null);
            var ending = Task.Run(worker.SetResult);
            starts.EndSwitch(committed: true, tookPending: false, running: null, start: () => { });
            await ending;
            await worker.Task;
            var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(10);
            while (Volatile.Read(ref started) == 0 && DateTime.UtcNow < deadline)
                await Task.Delay(1);
            Assert.Equal(1, Volatile.Read(ref started));
        }
    }

    private sealed class Entry : IDisposable
    {
        public bool Disposed { get; private set; }

        public void Dispose() => Disposed = true;
    }
}
