using RSyncStageCraft.Core.Storage;

namespace RSyncStageCraft.Core.Actors.Humans;

/// <summary>
/// BC7 brief r4, "The lease and its two holders": one BC7 save's lease, the
/// lock's shared handle plus one use of the save's captured storage session
/// (which keeps that root's shared <c>rsc-root.lock</c>). It has two kinds of
/// holder: the consumer (the save's foreground step, from creation until it
/// releases) and each native writer (a Penumbra task, from just before the
/// converter is invoked until that task ends). Native completion ends only
/// that holder. Whichever holder releases last settles the lease, exactly
/// once: owner.json is marked Ready, the shared handle is closed, the cleanup
/// procedure runs against the captured root, then the session use is
/// released. <see cref="Detach"/> (unload) wins over a later release: the
/// handles stay open until the game exits and nothing is settled. Thread safe.
/// </summary>
public sealed class HumanBc7Lease
{
    private readonly object gate = new();
    private readonly StorageLockHold lockHold;
    private readonly StorageSessionUse? sessionUse;
    private readonly HumanBc7Ownership ownership;
    private readonly Func<FileStream, bool> detacher;
    private readonly Action<HumanBc7Lease> settled;
    private int holders;
    private bool done;
    private bool detached;

    /// <param name="lockHold">The lease lock, created new and shared, with its ownership record written.</param>
    /// <param name="sessionUse">The lease's own use of the captured session (null only in tests that run without one).</param>
    /// <param name="convertFolder">The captured root's <c>convert/</c>; cleanup never uses another.</param>
    /// <param name="detacher">Unload: keeps one handle open until the game exits (production: <see cref="HumanCatalogueHoldSet.DetachHandle"/>).</param>
    /// <param name="settled">Called once, after cleanup, when the lease is settled (not when detached).</param>
    internal HumanBc7Lease(StorageLockHold lockHold, StorageSessionUse? sessionUse, string convertFolder, HumanBc7Ownership ownership,
        Func<FileStream, bool> detacher, Action<HumanBc7Lease> settled)
    {
        this.lockHold = lockHold ?? throw new ArgumentNullException(nameof(lockHold));
        this.sessionUse = sessionUse;
        ConvertFolder = convertFolder ?? throw new ArgumentNullException(nameof(convertFolder));
        this.ownership = ownership ?? throw new ArgumentNullException(nameof(ownership));
        this.detacher = detacher ?? throw new ArgumentNullException(nameof(detacher));
        this.settled = settled ?? throw new ArgumentNullException(nameof(settled));
        // The consumer holds the lease from its creation.
        holders = 1;
        Consumer = new Holder(this);
    }

    public string Id => ownership.Id;

    public string ConvertFolder { get; }

    public string Workspace => HumanBc7Workspaces.WorkspacePath(ConvertFolder, Id);

    /// <summary>The consumer's hold: released once, when the save no longer reads the workspace (after the entry write or refusal).</summary>
    public IDisposable Consumer { get; }

    /// <summary>The last cleanup's outcome, once settled; null before.</summary>
    public HumanBc7CleanupOutcome? Outcome { get; private set; }

    public bool IsSettled
    {
        get
        {
            lock (gate)
                return done;
        }
    }

    public bool IsDetached
    {
        get
        {
            lock (gate)
                return detached;
        }
    }

    /// <summary>
    /// A native writer's hold, taken <b>before</b> the converter is invoked.
    /// Null once the lease is settled or detached: the caller must then not invoke it.
    /// </summary>
    public IDisposable? TryAddNative()
    {
        lock (gate)
        {
            if (done || detached || holders == 0)
                return null;
            holders++;
        }
        return new Holder(this);
    }

    /// <summary>
    /// Unload: keeps the lock's handle and the session's root hold open until
    /// the game exits, so no cleanup can touch the workspace while a native
    /// writer or the consumer may still use it. False when already settled.
    /// A later release then settles nothing and closes nothing.
    /// </summary>
    public bool Detach()
    {
        lock (gate)
        {
            if (done || detached)
                return !done;
            detached = true;
        }
        var kept = Keep(FileStorageLocks.StreamOf(lockHold));
        if (sessionUse?.Session.TakeRootHold() is { } root)
            kept &= Keep(FileStorageLocks.StreamOf(root));
        return kept;
    }

    private bool Keep(FileStream? stream)
    {
        if (stream is null)
            return true;
        try
        {
            return detacher(stream);
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            return false;
        }
    }

    private void Release()
    {
        lock (gate)
        {
            holders--;
            if (holders > 0 || done || detached)
                return;
            done = true;
        }
        Settle();
    }

    private void Settle()
    {
        try
        {
            // 1. Ready, by atomic rename; a failure here only leaves Converting, which cleanup accepts.
            try
            {
                HumanBc7Workspaces.WriteOwnerState(Workspace, new HumanBc7OwnerState(HumanBc7OwnerState.CurrentFormat, ownership.Id,
                    ownership.CatalogueId, ownership.ProcessId, ownership.ProcessStartTicksUtc, HumanBc7OwnerState.Ready));
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
            }
            // 2. The shared handle closes: nothing of this save reads or writes the workspace any more.
            lockHold.Dispose();
            // 3. Cleanup against the captured root (a sweep that wins does it instead). It never throws into the
            // holder's release: a release runs after a written entry, and must not turn that save into a failure.
            try
            {
                Outcome = HumanBc7Workspaces.Cleanup(ConvertFolder, ownership.Id, ownership.CatalogueId);
            }
            catch (Exception exception) when (exception is not OutOfMemoryException)
            {
                Outcome = HumanBc7CleanupOutcome.Failed;
            }
        }
        finally
        {
            // 4. Then the session use, and with it the root hold.
            sessionUse?.Dispose();
            settled(this);
        }
    }

    /// <summary>One holder's release, once.</summary>
    private sealed class Holder(HumanBc7Lease lease) : IDisposable
    {
        private int released;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref released, 1) == 0)
                lease.Release();
        }
    }
}

/// <summary>
/// BC7 brief r4, "Timeouts and other limits": one BC7 save at a time in this
/// game process, including one still settling on an old root (L1) and one
/// detached at an earlier unload. This load's state is static; a detached
/// lease is also recorded in the process's <see cref="AppDomain"/> data (a
/// plain boolean, which outlives the plugin's unload), so a later load refuses
/// BC7 until the game restarts, whichever root it uses. The sweep's
/// same-process check remains as a second guard for the captured root.
/// </summary>
public static class HumanBc7Gate
{
    /// <summary>The process-wide record of a lease detached at unload (AppDomain data: a boolean, never an RSC type).</summary>
    internal const string DetachedKey = "RSyncStageCraft.Bc7LeaseDetached";

    private static readonly object Gate = new();
    private static HumanBc7Lease? active;
    private static bool reserved;
    private static bool closed;

    /// <summary>True when this game process detached a BC7 lease at an earlier (or this) unload: BC7 waits for a game restart.</summary>
    public static bool DetachedInThisProcess => AppDomain.CurrentDomain.GetData(DetachedKey) is true;

    /// <summary>Reserves the one BC7 save; false while another is running or settling, or after unload.</summary>
    public static bool TryReserve()
    {
        lock (Gate)
        {
            if (reserved || closed)
                return false;
            reserved = true;
            return true;
        }
    }

    /// <summary>
    /// The reservation's lease, once created. After unload has closed the gate
    /// (a save reserved before unload and still creating its lease), the lease
    /// is detached at once: it is never settled, closed or imported after unload.
    /// </summary>
    internal static void Attach(HumanBc7Lease lease)
    {
        ArgumentNullException.ThrowIfNull(lease);
        bool late;
        lock (Gate)
        {
            active = lease;
            late = closed;
        }
        if (late)
            DetachLease(lease);
    }

    /// <summary>Ends the reservation: when the lease is settled, or when a save ends before creating one.</summary>
    internal static void Free(HumanBc7Lease? lease)
    {
        lock (Gate)
        {
            if (lease is not null && !ReferenceEquals(active, lease))
                return;
            active = null;
            reserved = false;
        }
    }

    /// <summary>
    /// Unload: closes the gate (no new reservation, and a lease attached later
    /// is detached at once), then detaches the active lease, if any is not
    /// settled (its handles stay open until the game exits). True when there
    /// was none, it settled meanwhile, or it was detached with both handles kept.
    /// </summary>
    public static bool DetachAtUnload()
    {
        HumanBc7Lease? lease;
        lock (Gate)
        {
            closed = true;
            lease = active;
        }
        return lease is null || lease.IsSettled || DetachLease(lease) || lease.IsSettled;
    }

    private static bool DetachLease(HumanBc7Lease lease)
    {
        var kept = lease.Detach();
        if (lease.IsDetached)
            AppDomain.CurrentDomain.SetData(DetachedKey, true);
        return kept;
    }

    /// <summary>Test seam: forget any reservation, the closed gate and the process record (tests only; production frees through settlement).</summary>
    internal static void ResetForTests()
    {
        lock (Gate)
        {
            active = null;
            reserved = false;
            closed = false;
        }
        AppDomain.CurrentDomain.SetData(DetachedKey, null);
    }
}
