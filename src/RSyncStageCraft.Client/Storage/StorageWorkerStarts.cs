namespace RSyncStageCraft.Core.Storage;

/// <summary>
/// Live data root (design r6, section 4, step 6; Codex's review of 57aab98):
/// the background worker's deferred start across switches, and which switch
/// runs. A switch's handoff that finds the old worker still running leaves a
/// start pending until that worker's task has ended. A pending start is never
/// dropped: it runs once its task has ended and no switch runs, or it is
/// superseded (a later switch takes it, or the unload cancels it).
/// <list type="bullet">
/// <item>A switch begins and takes the pending start in one step (one lock),
/// so a start can never be taken by nobody.</item>
/// <item>A start whose task ends while a switch runs is marked ready and run
/// when that switch ends, whatever its outcome (the caller's start checks
/// that its session is still current).</item>
/// <item>A switch that took a pending start and did not commit arms it again
/// on the worker task still running (A to B, B's start pending, C refused:
/// B's worker still starts).</item>
/// <item>Admission (Codex's review of 30583d4): only the published session's
/// worker may start, and only once no other session's worker runs
/// (<see cref="MayStart"/>). The caller publishes a session
/// (<see cref="Publish"/>) and admits a worker under one lock of its own, the
/// same lock under which a switch's handoff reads the running worker. So a
/// start delayed past a later publication is refused, and a worker admitted
/// before it is the one that handoff cancels. A refused start is an obsolete
/// session's, or one made while the earlier worker still runs: the published
/// session's start is armed by its own handoff. A handoff that finds the
/// published session's worker already running leaves it
/// (<see cref="NeedsHandOff"/>).</item>
/// </list>
/// The start actions run outside this class's lock, and no caller's lock is
/// taken inside it. Thread safe.
/// </summary>
public sealed class StorageWorkerStarts
{
    private readonly object sync = new();
    private Pending? pending;
    private bool switching;
    private bool closed;
    private object? published;

    /// <summary>True while a switch runs.</summary>
    public bool Switching
    {
        get
        {
            lock (sync)
                return switching;
        }
    }

    /// <summary>True while a start waits (for its task to end, or for the running switch to end).</summary>
    public bool HasPending
    {
        get
        {
            lock (sync)
                return pending is not null;
        }
    }

    /// <summary>
    /// <paramref name="session"/> is the one whose worker may start from now
    /// on (at load, and at a switch's commit before its worker handoff). Call
    /// it under the lock that admits workers.
    /// </summary>
    public void Publish(object session)
    {
        ArgumentNullException.ThrowIfNull(session);
        lock (sync)
        {
            if (!closed)
                published = session;
        }
    }

    /// <summary>
    /// True when <paramref name="session"/>'s worker may start: it is the
    /// published session, <see cref="Close"/> has not run, its worker is not
    /// already the running one (<paramref name="runningSession"/>), and no
    /// other session's worker still runs (<paramref name="runningEnded"/>: the
    /// worker task last started has ended). A start refused for that last
    /// reason is never the only one: the handoff that cancelled that worker
    /// arms the published session's start for when it ends. Call it under the
    /// lock that admits workers, and start the worker under that lock.
    /// </summary>
    public bool MayStart(object session, object? runningSession, bool runningEnded)
    {
        ArgumentNullException.ThrowIfNull(session);
        lock (sync)
        {
            if (closed || !ReferenceEquals(published, session) || ReferenceEquals(runningSession, session))
                return false;
            return runningSession is null || runningEnded;
        }
    }

    /// <summary>
    /// A switch's handoff to <paramref name="current"/>: false when the
    /// running worker is already <paramref name="current"/>'s (a deferred start
    /// admitted it after the publication, once the earlier worker had ended),
    /// so it is neither cancelled nor started again. Call it under the lock
    /// that admits workers.
    /// </summary>
    public static bool NeedsHandOff(object current, object? runningSession)
    {
        ArgumentNullException.ThrowIfNull(current);
        return !ReferenceEquals(runningSession, current);
    }

    /// <summary>
    /// A switch begins: false when another runs or after <see cref="Close"/>.
    /// The pending start, if any, is taken and superseded in the same step;
    /// <paramref name="tookPending"/> says so, for <see cref="EndSwitch"/>.
    /// </summary>
    public bool TryBeginSwitch(out bool tookPending)
    {
        lock (sync)
        {
            tookPending = false;
            if (switching || closed)
                return false;
            switching = true;
            if (pending is { } taken)
            {
                pending = null;
                taken.Superseded = true;
                tookPending = true;
            }
            return true;
        }
    }

    /// <summary>
    /// The switch ended. A start that became ready meanwhile runs now. If the
    /// switch took a pending start and did not commit, <paramref name="start"/>
    /// (the current session's) is armed again on <paramref name="running"/>.
    /// </summary>
    public void EndSwitch(bool committed, bool tookPending, Task? running, Action start)
    {
        ArgumentNullException.ThrowIfNull(start);
        Action? ready = null;
        lock (sync)
        {
            switching = false;
            if (pending is { Ready: true } done)
            {
                pending = null;
                ready = done.Start;
            }
        }
        ready?.Invoke();
        if (tookPending && !committed && ready is null)
            StartWhenEnded(running ?? Task.CompletedTask, start, entry: null);
    }

    /// <summary>
    /// Leaves <paramref name="start"/> pending until <paramref name="running"/>
    /// has ended (any earlier pending start is superseded). Then
    /// <paramref name="entry"/> is released, and the start runs at once, or,
    /// while a switch runs, when it ends.
    /// </summary>
    public void StartWhenEnded(Task running, Action start, IDisposable? entry)
    {
        ArgumentNullException.ThrowIfNull(running);
        ArgumentNullException.ThrowIfNull(start);
        var mine = new Pending(start);
        lock (sync)
        {
            if (closed)
                mine.Superseded = true;
            else
            {
                if (pending is { } earlier)
                    earlier.Superseded = true;
                pending = mine;
            }
        }
        _ = running.ContinueWith(_ =>
        {
            entry?.Dispose();
            lock (sync)
            {
                if (mine.Superseded || !ReferenceEquals(pending, mine))
                    return;
                if (switching)
                {
                    // Run when the switch ends (EndSwitch), unless that switch took it.
                    mine.Ready = true;
                    return;
                }
                pending = null;
            }
            mine.Start();
        }, CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
    }

    /// <summary>Unload: the pending start is superseded, and no switch begins and no worker is admitted from now on.</summary>
    public void Close()
    {
        lock (sync)
        {
            closed = true;
            published = null;
            if (pending is { } taken)
                taken.Superseded = true;
            pending = null;
        }
    }

    private sealed class Pending(Action start)
    {
        public Action Start { get; } = start;

        // Both under `sync`.
        public bool Superseded { get; set; }

        public bool Ready { get; set; }
    }
}
