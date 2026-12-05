using Dalamud.Plugin;
using RSyncStageCraft.Adapters;
using RSyncStageCraft.Core.Actors.Humans;
using RSyncStageCraft.Core.Storage;

namespace RSyncStageCraft;

/// <summary>
/// S1: the appearance-data location at this load. It is resolved first,
/// before the download cache, the saved looks' store or the human runner is
/// built (<see cref="StorageStartupResolver"/>): the worker lease of this game
/// process is honoured before anything else, then an interrupted move is
/// recovered, then the location record is read or created. When a pending
/// move passes its checks, its worker starts here and appearances stay
/// unavailable for this load; the next load uses the new location. A move
/// never runs while appearances are composed.
/// S2: a compression pass is admitted the same way (only at load, under S2's
/// record lock and the exclusive in-use lock) and its worker starts here too;
/// Settings, Storage only records or withdraws a choice. The "Compress new
/// files" setting is applied to the folders by <see cref="ApplyFolderCompression"/>.
/// </summary>
internal sealed class StorageLocationRun
{
    private static readonly TimeSpan UnloadWait = TimeSpan.FromSeconds(5);

    private readonly Action<string> log;
    private readonly CancellationTokenSource stopping = new();
    private readonly object gate = new();
    private readonly StorageMoveWorker? move;
    private readonly Task? worker;
    private readonly StorageCompressionWorker? pass;
    private readonly Task? passWorker;
    private readonly FileStorageLocks locks;
    private readonly FileStorageSlots slots;
    private readonly HumanCatalogueProcess process;
    private readonly ProcessStorageMoveLease lease;
    private readonly NativeFileCompression compression = new();
    private StorageSlotHold? slot;
    private StorageBackgroundWorker? background;
    private Task? backgroundTask;
    // r6: "Compress RSC files" changes, applied one at a time and always to the latest choice.
    private StorageLatestChoice<bool>? setting;
    private int released;
    private string? workMessage;
    private StorageCommitRecord? commitRead;
    private readonly StorageSnapshot<IReadOnlyList<StorageLocationEntry>> knownLocations = new(TimeSpan.FromSeconds(2));
    private readonly StorageSnapshot<IReadOnlyList<(string Staging, string? Refusal)>> setupFolders = new(TimeSpan.FromSeconds(2));
    private readonly StorageSnapshot<StorageLocationState?> workState = new(TimeSpan.FromSeconds(2));
    private readonly StorageSnapshot<bool> upgradeNotice = new(TimeSpan.FromSeconds(2));
    private readonly StorageSnapshot<IReadOnlyList<(StorageLocationEntry Location, long? Bytes)>> oldDownloads = new(TimeSpan.FromMinutes(1));
    private readonly StorageSnapshot<StorageClearDownloadsRequest?> clearPending = new(TimeSpan.FromSeconds(2));
    private readonly StorageSnapshot<string?> firstLoadChoice = new(TimeSpan.FromSeconds(2));
    private StorageCompressionRecord? passRecord;
    private string? passMessage;
    private IReadOnlyList<string> folderNotes = [];
    private string? pendingRoot;
    private bool hasPending;
    private string? moveText;
    private volatile bool shutDown;
    private StorageLockHold? inUse;
    private StorageLockHold? rootHold;
    private string? redirectRoot;
    private bool hasRedirect;

    internal StorageLocationRun(StorageLayout layout, HumanCatalogueProcess process, IReadOnlyList<string> forbidden, Func<string?> modFolder,
        Action<string> log)
    {
        Layout = layout ?? throw new ArgumentNullException(nameof(layout));
        Forbidden = forbidden ?? throw new ArgumentNullException(nameof(forbidden));
        ModFolder = modFolder ?? throw new ArgumentNullException(nameof(modFolder));
        this.log = log ?? throw new ArgumentNullException(nameof(log));
        this.process = process;
        var lease = this.lease = new ProcessStorageMoveLease();
        locks = new FileStorageLocks(layout);
        slots = new FileStorageSlots(layout);
        // r6: every load coordinates its data root (design section 2.1); the final path from an open handle is the canonical one.
        Roots = new StorageRootContext(StorageLayout.NewInstallationRoot, locks) { CanonicalFolder = StorageNative.FinalFolderPath };
        StorageStartup startup;
        try
        {
            startup = StorageStartupResolver.Resolve(new StorageStartupContext(layout, process, lease, forbidden, modFolder, HumanSharedActorRun.HoldFolder,
                () => HumanCatalogueRetentionMarker.IsSet(process, out _), StorageDestination.LocalFixedDrive, StorageDestination.FreeBytes)
                {
                    JournalCleanup = StorageNative.JournalCleanup,
                    Locks = locks,
                    Compression = compression,
                    Roots = Roots,
                    Slots = slots,
                });
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            // The type only: an exception message may name a path.
            startup = new StorageStartup(StorageStartupKind.Unavailable, null, null, null, null, null, false,
                [$"Saved looks and downloads are unavailable for this load: the storage location could not be checked ({exception.GetType().Name})."], []);
        }
        // r6 (design section 4.6, D-B): a Ready load takes one slot, then locks and releases the maintenance byte, before any
        // stored file is touched (the download cache's first read included). No slot within 30 s: the load fails closed.
        if (startup.Kind == StorageStartupKind.Ready)
        {
            StorageSlotHold? taken;
            string? slotRefusal;
            try
            {
                taken = StorageSlotUse.Begin(slots, Roots.Wait, Roots.UtcNow, out slotRefusal);
            }
            catch (Exception exception) when (exception is not OutOfMemoryException)
            {
                taken = null;
                slotRefusal = $"storage busy: the storage slots could not be checked ({exception.GetType().Name})";
            }
            if (taken is null)
            {
                startup.Hold?.Dispose();
                startup.RootHold?.Dispose();
                startup = startup with
                {
                    Kind = StorageStartupKind.Unavailable,
                    CatalogueRoot = null,
                    CacheRoot = null,
                    Hold = null,
                    RootHold = null,
                    Notes = startup.Notes.Append($"Saved looks and downloads are unavailable for this load: {slotRefusal}.").ToList(),
                };
            }
            else
            {
                slot = taken;
                if (FileStorageSlots.StreamOf(taken) is { } slotStream)
                    StorageInUseRetention.Register(slotStream);
            }
        }
        Startup = startup;
        // S2: a Ready load keeps its shared in-use lock for the whole load; it stays with any files retained at unload.
        if (startup is { Kind: StorageStartupKind.Ready, Hold: { } shared })
        {
            inUse = shared;
            if (FileStorageLocks.StreamOf(shared) is { } stream)
                StorageInUseRetention.Register(stream);
        }
        // r6: the shared root hold is kept for the whole Ready load too, and stays with any files retained at unload.
        if (startup is { Kind: StorageStartupKind.Ready, RootHold: { } root })
        {
            rootHold = root;
            if (FileStorageLocks.StreamOf(root) is { } stream)
                StorageInUseRetention.Register(stream);
        }
        ReadRedirect();
        pendingRoot = startup.PendingRoot;
        hasPending = startup.HasPending;
        foreach (var note in startup.Notes)
            log("RSC storage: " + note);
        if (startup is { Kind: StorageStartupKind.MoveStarting, Plan: { } plan })
        {
            var begun = StorageMoveWorker.Begin(layout, plan, lease, process, Guid.NewGuid().ToString("N"), out var refusal);
            move = begun;
            if (begun is null)
            {
                startup.RootHold?.Dispose();
                startup.Hold?.Dispose();
                moveText = $"The move was not started: {refusal}.";
                log("RSC storage: " + moveText);
            }
            else
            {
                // S2: the worker owns the exclusive in-use lock and releases it after the lease, when it has wholly exited.
                if (startup.Hold is { } exclusive)
                    begun.Own(exclusive);
                if (startup.RootHold is { } sourceRoot)
                    begun.OwnSourceRoot(sourceRoot);
                // r6 (design section 2.3): the destination is claimed before the copy and again before the commit.
                if (startup.InstallId is { } id)
                    begun.Claims = (Roots, id);
                // The lease is already held; the worker releases it only when it has wholly exited.
                worker = Task.Run(async () =>
                {
                    var (_, text) = await begun.RunAsync(stopping.Token).ConfigureAwait(false);
                    if (!shutDown)
                        log("RSC storage: " + text);
                });
            }
        }
        if (startup is { Kind: StorageStartupKind.CompressionStarting, Pass: { } admitted })
        {
            // The resolver took the lease and recorded the attempt; the worker owns both locks and releases them after the lease.
            var begun = StorageCompressionWorker.Begin(layout, admitted, lease, compression, StorageDestination.FreeBytes);
            begun.Own(startup.Hold!, startup.RecordHold!);
            pass = begun;
            passWorker = Task.Run(async () =>
            {
                string text;
                try
                {
                    (_, text) = await begun.RunAsync(stopping.Token).ConfigureAwait(false);
                }
                catch (Exception exception) when (exception is not OutOfMemoryException)
                {
                    // The type only. The lease and both locks are already released; the record stays Running and the next load counts the attempt.
                    text = $"The compression pass stopped unexpectedly ({exception.GetType().Name}); the next load counts it as an interrupted attempt.";
                }
                if (!shutDown)
                    log("RSC storage: " + text);
            });
        }
        ReadPassRecord();
    }

    internal StorageLayout Layout { get; }

    /// <summary>r6: this load's root coordination.</summary>
    internal StorageRootContext Roots { get; }

    /// <summary>The folders a destination may not overlap (besides the settings folder and the current root).</summary>
    internal IReadOnlyList<string> Forbidden { get; }

    /// <summary>r1: Penumbra's mod folder, read when a root is checked; null when Penumbra does not report one (the root is then refused).</summary>
    internal Func<string?> ModFolder { get; }

    internal StorageStartup Startup { get; }

    /// <summary>True when this load may compose appearances at <see cref="StorageStartup.CatalogueRoot"/> and <see cref="StorageStartup.CacheRoot"/>.</summary>
    internal bool Ready => Startup.Kind == StorageStartupKind.Ready;

    internal bool MoveRunning => worker is { IsCompleted: false };

    /// <summary>S2: true while this load's compression pass runs.</summary>
    internal bool PassRunning => passWorker is { IsCompleted: false };

    /// <summary>S2: the pass record as last read (at load, or after a choice or withdrawal here); null when there is none or it is unreadable.</summary>
    internal StorageCompressionRecord? PassRecord
    {
        get
        {
            lock (gate)
                return passRecord;
        }
    }

    /// <summary>S2: this load's pass worker's step or result, or the last choice's outcome.</summary>
    internal string? PassText => pass?.Progress ?? passMessage;

    /// <summary>S2: what the folder sequence did at this load (relative names only).</summary>
    internal IReadOnlyList<string> FolderNotes
    {
        get
        {
            lock (gate)
                return folderNotes;
        }
    }

    /// <summary>The move worker's step, or why it did not start; null when no move belongs to this load.</summary>
    internal string? MoveText => move?.Progress ?? moveText;

    internal (bool HasPending, string? Root) Pending
    {
        get
        {
            lock (gate)
                return (hasPending, pendingRoot);
        }
    }

    /// <summary>Records a move for the next load (null: back to the default); null when recorded, otherwise why not.</summary>
    internal string? Choose(string? root)
    {
        if (!Ready)
            return "A location can be chosen only while saved looks are available.";
        // S2: a move is never recorded beside a pending compression pass.
        if (StorageCompressionPass.IsActive(Layout))
            return "A compression pass is pending; withdraw it first.";
        // r6: a copy of saved looks and a data root change are never pending together.
        if (StorageRedirect.Read(Layout, out _) != StorageReadStatus.Absent)
            return "A data root change is pending; withdraw it first.";
        string? full = null;
        if (root is not null && (full = StorageDestination.Normalize(root, out var refusal)) is null)
            return refusal;
        var result = StoragePending.Choose(Layout, full, Startup.ActiveRoot, Forbidden, ModFolder, StorageDestination.LocalFixedDrive);
        if (result is null)
        {
            lock (gate)
            {
                hasPending = true;
                pendingRoot = full;
            }
        }
        return result;
    }

    /// <summary>Withdraws a pending choice; true when none remains.</summary>
    internal bool Withdraw()
    {
        if (MoveRunning)
            return false;
        var withdrawn = StoragePending.Withdraw(Layout);
        if (withdrawn)
        {
            lock (gate)
            {
                hasPending = false;
                pendingRoot = null;
            }
        }
        return withdrawn;
    }

    /// <summary>r6 (design section 5.1, D-C): the data root a pending "Use this data root" moves to at the next load.</summary>
    internal (bool HasRedirect, string? Root) Redirect
    {
        get
        {
            lock (gate)
                return (hasRedirect, redirectRoot);
        }
    }

    /// <summary>r6: the locations used before (Settings lists each with "Use this data root"). Read at most every 2 s (Settings draws every frame).</summary>
    internal IReadOnlyList<StorageLocationEntry> KnownLocations() => knownLocations.Get(() =>
    {
        try
        {
            return StorageKnownLocations.Read(Layout);
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            return [];
        }
    });

    /// <summary>
    /// r6 (design section 5.1): "Use this data root" (null: the settings
    /// folder's older default). Recorded for the next load; nothing is copied.
    /// Null when recorded, otherwise why not.
    /// </summary>
    internal string? ChooseRoot(string? root)
    {
        if (!Ready && !CanRecoverRoot)
            return "A data root can be chosen only while saved looks are available, or when this load could not use its data root.";
        if (Startup.InstallId is null)
            return "This installation's id is not in place yet; reload the plugin first.";
        string? result;
        try
        {
            // Design section 2.4: before the first load has finished there is no location to redirect from; the next first load uses the choice.
            var status = StorageFiles.Read(Layout.CommitPath, out StorageCommitRecord? commit);
            if (status == StorageReadStatus.Absent)
                result = root is null
                    ? "A new installation keeps its data in a data root; choose a folder."
                    : StorageFirstLoad.ChooseRoot(Layout, Startup.InstallId, root, Forbidden, ModFolder, StorageDestination.LocalFixedDrive);
            else
                // The recorded location, also when this load could not use it (the redirect commits at the next load, before that root is opened).
                result = StorageRedirect.Choose(Layout, Startup.InstallId, root, status == StorageReadStatus.Read ? commit!.Root : Startup.ActiveRoot,
                    Forbidden, ModFolder, StorageDestination.LocalFixedDrive);
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            result = $"The choice could not be checked ({exception.GetType().Name}).";
        }
        ReadRedirect();
        firstLoadChoice.Reset();
        return result;
    }

    /// <summary>
    /// r6 (design section 2.4): this load is unavailable because its data root
    /// could not be used, and Settings offers "Choose a data root" (or the
    /// take-over). The choice is recorded only, and every check runs again at
    /// the next load; nothing is created now.
    /// </summary>
    internal bool CanRecoverRoot =>
        Startup is { Kind: StorageStartupKind.Unavailable, RootIssue.Offer: StorageRootOffer.ChooseRoot or StorageRootOffer.TakeOver or StorageRootOffer.TryAgain,
            InstallId: not null };

    /// <summary>r6 (2.4): a new installation's chosen first data root that differs from the default, if any. Read at most every 2 s.</summary>
    internal string? FirstLoadChoice => firstLoadChoice.Get(ReadFirstLoadChoice);

    /// <summary>r6 (2.4): withdraws a new installation's chosen first data root; the next first load uses the default again.</summary>
    internal string? WithdrawFirstLoadChoice()
    {
        firstLoadChoice.Reset();
        if (Startup.InstallId is not { } id)
            return "This installation's id is not in place yet; reload the plugin first.";
        try
        {
            return StorageFirstLoad.ChooseRoot(Layout, id, Roots.DefaultRoot, Forbidden, ModFolder, _ => true);
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            return $"It could not be recorded ({exception.GetType().Name}).";
        }
    }

    private string? ReadFirstLoadChoice()
    {
        try
        {
            return StorageFiles.Read(Layout.CommitPath, out StorageCommitRecord? _) == StorageReadStatus.Absent &&
                StorageFirstLoad.Chosen(Layout) is { } chosen && !StorageLayout.SameRoot(chosen, Roots.DefaultRoot)
                ? chosen
                : null;
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            return null;
        }
    }

    /// <summary>r6: withdraws a pending "Use this data root"; true when none remains.</summary>
    internal bool WithdrawRoot()
    {
        var withdrawn = StorageRedirect.Withdraw(Layout);
        ReadRedirect();
        return withdrawn;
    }

    /// <summary>
    /// r6 (design section 2.1, D-G): "Take over this data root", after the
    /// owner's confirmation. It needs the root's exclusive hold, so it is
    /// refused while any new-build installation uses the root. The next load
    /// uses it. Null when this installation owns the root afterwards.
    /// </summary>
    internal string? TakeOver(string root)
    {
        if (Startup.InstallId is not { } id)
            return "This installation's id is not in place yet; reload the plugin first.";
        var notes = new List<string>();
        string? refusal;
        try
        {
            refusal = StorageRootAccess.Claim(Layout, Roots, id, root, takeOver: true, "take-over", notes);
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            refusal = $"the data root could not be taken over ({exception.GetType().Name})";
        }
        foreach (var note in notes)
            log("RSC storage: " + note);
        return refusal is null ? null : char.ToUpperInvariant(refusal[0]) + refusal[1..] + ".";
    }

    /// <summary>r6 (design section 2.2): "Try again" after a first load's rename attempts failed; the next load makes 3 more.</summary>
    internal string? TryFirstLoadAgain()
    {
        try
        {
            return StorageFirstLoad.TryAgain(Layout);
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            return $"It could not be recorded ({exception.GetType().Name}).";
        }
    }

    /// <summary>r6: this installation's unfinished setup folders, each with why it is only listed (null: removal may be offered). Read at most every 2 s.</summary>
    internal IReadOnlyList<(string Staging, string? Refusal)> SetupFolders() => setupFolders.Get(ReadSetupFolders);

    private IReadOnlyList<(string Staging, string? Refusal)> ReadSetupFolders()
    {
        try
        {
            var id = Startup.InstallId;
            return StorageFirstLoad.Unfinished(Layout)
                .Select(attempt => (attempt.Staging, id is null ? "this installation's id is not in place" : StorageFirstLoad.RemovalRefusal(Layout, id, attempt.Staging)))
                .ToList();
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            return [];
        }
    }

    /// <summary>r6: "Remove unfinished setup folder", after the owner's confirmation. Null when removed.</summary>
    internal string? RemoveSetupFolder(string staging)
    {
        if (Startup.InstallId is not { } id)
            return "This installation's id is not in place.";
        try
        {
            setupFolders.Reset();
            var refusal = StorageFirstLoad.Remove(Layout, id, staging);
            return refusal is null ? null : char.ToUpperInvariant(refusal[0]) + refusal[1..] + ".";
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            return $"The folder could not be removed ({exception.GetType().Name}).";
        }
    }

    private void ReadRedirect()
    {
        bool has = false;
        string? root = null;
        try
        {
            if (StorageRedirect.Read(Layout, out var choice) == StorageReadStatus.Read)
            {
                has = true;
                root = choice!.Root;
            }
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
        }
        lock (gate)
        {
            hasRedirect = has;
            redirectRoot = root;
        }
    }

    /// <summary>r6: the committed location this Ready load uses (read once, at its first use); null otherwise.</summary>
    internal StorageCommitRecord? Commit
    {
        get
        {
            if (!Ready)
                return null;
            lock (gate)
            {
                if (commitRead is null && StorageFiles.Read(Layout.CommitPath, out StorageCommitRecord? commit) == StorageReadStatus.Read &&
                    StorageLayout.SameRoot(commit!.Root, Startup.ActiveRoot))
                    commitRead = commit;
                return commitRead;
            }
        }
    }

    /// <summary>r6: the status line: the background worker's step or result, or the last owner action's outcome.</summary>
    internal string? WorkText => background?.Progress ?? ActionText;

    /// <summary>r6: the last owner action's outcome (shown beside the status line).</summary>
    internal string? ActionText
    {
        get
        {
            lock (gate)
                return workMessage;
        }
    }

    /// <summary>r6: true while this load's background worker runs.</summary>
    internal bool WorkRunning => backgroundTask is { IsCompleted: false };

    /// <summary>
    /// r6 (design sections 4.3 to 4.6): starts this Ready load's background
    /// worker, after the cache, the store and the runner were composed. It
    /// runs only while this installation owns the data root, and only when
    /// NTFS compression is available. <paramref name="settingOn"/> is read
    /// again before each file.
    /// </summary>
    internal void StartBackground(Func<bool> settingOn)
    {
        ArgumentNullException.ThrowIfNull(settingOn);
        if (!Ready || backgroundTask is not null || slot is not { } own || shutDown)
            return;
        if (!Startup.RootOwned)
        {
            workMessage = "Stored-file work does not run: this installation does not own the data root (it is used for saved looks and downloads only).";
            return;
        }
        if (Commit is not { } commit)
        {
            workMessage = NoLocationRecord;
            return;
        }
        var worker = new StorageBackgroundWorker(new StorageWorkerContext(Layout, commit, locks, slots, own, compression, lease, process,
            HumanSharedActorRun.HoldFolder)
        {
            SettingOn = settingOn,
            FreeBytes = StorageDestination.FreeBytes,
            RetentionMarkerSet = () => HumanCatalogueRetentionMarker.IsSet(process, out _),
        });
        background = worker;
        backgroundTask = Task.Run(async () =>
        {
            try
            {
                await worker.RunAsync(stopping.Token).ConfigureAwait(false);
            }
            catch (Exception exception) when (exception is not OutOfMemoryException)
            {
                // The type only. An open file entry stays open; the next start counts it as interrupted.
                if (!shutDown)
                    log($"RSC storage: stored-file work stopped unexpectedly ({exception.GetType().Name}).");
            }
        });
    }

    /// <summary>
    /// r6 (design section 4.2): "Compress RSC files" applied at once, in the
    /// running process: the folder sequence runs off the framework thread.
    /// Changes are applied one at a time by one task, always to the latest
    /// choice: a change made while another is being applied is applied next,
    /// and an older choice never finishes after a newer one. If another game
    /// process holds the record lock, it is retried once a second for up to
    /// 30 s, then left to the next idle moment (r6 r3: it stays pending until
    /// applied, superseded by a newer choice or ended by unload; see
    /// <see cref="StorageSettingRetry"/>).
    /// The task is waited for at unload, and this load's holds are kept until it has ended.
    /// </summary>
    internal void ApplyCompressionNow(bool on)
    {
        if (!Ready)
            return;
        var choice = LazyInitializer.EnsureInitialized(ref setting, () => new StorageLatestChoice<bool>(ApplySettingAsync, stopping.Token,
            exception => log($"RSC storage: the compression setting could not be applied ({exception.GetType().Name}).")));
        choice.Set(on);
    }

    private async Task ApplySettingAsync(bool on, Func<bool> superseded, CancellationToken cancellationToken)
    {
        // r6 r3: the change is the folder attribute and the location's state; each part is applied once, and the choice
        // stays pending while either part finds the record lock held by another game process (or the state record could
        // not be reached for a moment).
        var done = on ? "New files are compressed from now on." : "New files are no longer compressed. Nothing was decompressed.";
        var foldersApplied = false;
        var stateDone = false;
        var attempts = 0;
        string? cause = null;
        string? shown = null;
        string? loggedFailure = null;
        await StorageSettingRetry.RunAsync(() =>
        {
            cause = LockWait;
            if (!foldersApplied)
                foldersApplied = ApplyFolderCompression(on, logRepeatedNotes: attempts++ == 0);
            if (!foldersApplied)
                return false;
            if (!stateDone)
            {
                if (Commit is not { } commit)
                {
                    // The reason no stored-file work runs stays shown; only a waiting line of this change is replaced by it.
                    if (shown is not null)
                    {
                        lock (gate)
                            workMessage = NoLocationRecord;
                    }
                    return stateDone = true;
                }
                string? recorded;
                try
                {
                    recorded = StorageWork.SettingChanged(Layout, locks, commit, on);
                }
                catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
                {
                    // Retried like a held lock, under its own status line; the type only (a message may name a path), logged when it changes.
                    cause = RecordsUnreachable;
                    if (loggedFailure != exception.GetType().Name)
                    {
                        loggedFailure = exception.GetType().Name;
                        log($"RSC storage: the compression setting is retried ({loggedFailure}).");
                    }
                    return false;
                }
                stateDone = recorded != StorageCompressionStates.Busy;
                if (stateDone)
                    Report(recorded, done);
            }
            return stateDone;
        }, superseded, () => StorageActivityGate.Shared.ForegroundActive, () =>
        {
            // Shown once per cause, so a later message (another action's result) is not overwritten while this one waits.
            if (cause is null || cause == shown)
                return;
            shown = cause;
            lock (gate)
                workMessage = cause;
        }, Task.Delay, MonotonicNow, cancellationToken).ConfigureAwait(false);
    }

    private const string LockWait = "Compression setting: waiting for another game process.";

    private const string RecordsUnreachable = "Compression setting: the storage records could not be reached; it is retried when RSC is idle.";

    private const string NoLocationRecord = "Stored-file work does not run: the storage location record could not be read.";

    /// <summary>r6 r3: a clock that a change of the system time never moves (for the retry windows).</summary>
    private static DateTime MonotonicNow() => DateTime.UnixEpoch.AddMilliseconds(Environment.TickCount64);

    /// <summary>D-A: whether the one-time upgrade notice is due. Read at most every 2 s.</summary>
    internal bool NeedsUpgradeConfirmation(bool settingOn) => Ready && settingOn && upgradeNotice.Get(() => StorageWork.NeedsUpgradeConfirmation(Layout, settingOn: true));

    /// <summary>D-A: the owner confirmed: existing files are compressed in the background from now on.</summary>
    internal string? ConfirmExistingFiles() => Report(StorageWork.ConfirmExistingFiles(Layout, locks), "Existing files are compressed in the background when RSC is idle.");

    /// <summary>4.4: "Decompress stored files", after the confirmation; the caller has turned the setting off first.</summary>
    internal string? RequestDecompression() =>
        Commit is { } commit ? Report(StorageWork.RequestDecompression(Layout, locks, commit), "Decompressing stored files when RSC is idle.") : NotReady;

    /// <summary>4.4: "Stop decompression".</summary>
    internal string? StopDecompression() =>
        Commit is { } commit ? Report(StorageWork.StopDecompression(Layout, locks, commit), "Decompression stops between files.") : NotReady;

    /// <summary>4.7: "Check stored files".</summary>
    internal string? RequestCheck() =>
        Commit is { } commit ? Report(StorageWork.RequestCheck(Layout, locks, commit), "Stored files are checked when RSC is idle.") : NotReady;

    /// <summary>4.7: the owner's reset of an interrupt STOP (confirmed).</summary>
    internal string? ResetInterrupt() =>
        Commit is { } commit ? Report(StorageWork.ResetInterrupt(Layout, locks, commit), "The file's stop was reset; work there starts again.") : NotReady;

    /// <summary>r6: this location's compression state as recorded; null when not Ready or unreadable. Read at most every 2 s.</summary>
    internal StorageLocationState? WorkState => workState.Get(() => Commit is { } commit ? StorageWork.Location(Layout, commit) : null);

    /// <summary>D-E: the saved looks that use the STOP's file, as the store lists them now.</summary>
    internal IReadOnlyList<(string Label, string ShortId)> StopLooks()
    {
        try
        {
            return Commit is { } commit ? StorageWork.StopLooks(Layout, commit).Looks : [];
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return [];
        }
    }

    /// <summary>D-E: after "Remove these saved looks", the STOP goes once its file is gone.</summary>
    internal string? AfterRemoval() => Commit is { } commit ? Report(StorageWork.AfterRemoval(Layout, locks, commit), null) : NotReady;

    /// <summary>5.1: the old download caches by location (not the active one), with their sizes. Measured at most once a minute.</summary>
    internal IReadOnlyList<(StorageLocationEntry Location, long? Bytes)> OldDownloads() => oldDownloads.GetInBackground(() =>
    {
        try
        {
            return KnownLocations().Where(location => !StorageLayout.SameRoot(location.Root, Startup.ActiveRoot))
                .Select(location => (location, StorageClearDownloads.Size(Layout, location.Root))).ToList();
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            return [];
        }
    }, []);

    /// <summary>5.1: "Clear old downloads", recorded for the next load. Null when recorded.</summary>
    internal string? RequestClearDownloads(StorageLocationEntry location, bool noOlderBuildConfirmed)
    {
        ArgumentNullException.ThrowIfNull(location);
        if (Commit is not { } commit)
            return NotReady;
        try
        {
            clearPending.Reset();
            return StorageClearDownloads.Request(Layout, commit, location.CatalogueId, location.Root, noOlderBuildConfirmed, Startup.InstallId);
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            return $"The request could not be saved ({exception.GetType().Name}).";
        }
    }

    /// <summary>5.1: the pending "Clear old downloads" request, if any. Read at most every 2 s.</summary>
    internal StorageClearDownloadsRequest? ClearDownloadsPending =>
        clearPending.Get(() => StorageClearDownloads.Read(Layout, out var request) == StorageReadStatus.Read ? request : null);

    internal bool WithdrawClearDownloads()
    {
        var withdrawn = StorageClearDownloads.Withdraw(Layout);
        clearPending.Reset();
        return withdrawn;
    }

    private const string NotReady = "Saved looks and downloads are not available at this load.";

    private string? Report(string? refusal, string? done)
    {
        workState.Reset();
        upgradeNotice.Reset();
        var text = refusal is null ? done : char.ToUpperInvariant(refusal[0]) + refusal[1..] + (refusal.EndsWith('.') ? string.Empty : ".");
        if (text is not null)
        {
            lock (gate)
                workMessage = text;
        }
        return refusal;
    }

    /// <summary>S2: records a pass for the next load; null when recorded, otherwise why not (nothing written).</summary>
    internal string? ChooseCompression(StorageCompressionAction action)
    {
        if (!Ready)
            return "A compression pass can be chosen only while saved looks are available.";
        var refusal = StorageCompressionPass.Choose(Layout, locks, action);
        passMessage = refusal;
        ReadPassRecord();
        return refusal;
    }

    /// <summary>S2: withdraws a pending pass; null when withdrawn, otherwise why not (a failed write says the pass still runs).</summary>
    internal string? WithdrawCompression()
    {
        var refusal = StorageCompressionPass.Withdraw(Layout, locks);
        passMessage = refusal;
        ReadPassRecord();
        return refusal;
    }

    /// <summary>
    /// S2: "Compress new files", applied at a Ready load after the cache's
    /// constructor and before any RSC write. While it has never been on,
    /// nothing is touched, written or called.
    /// </summary>
    /// <returns>r6 r3: false only when the record lock was held by another load or game process (retry later).</returns>
    /// <param name="on">The setting.</param>
    /// <param name="logRepeatedNotes">r6 r3: false for a retry of one change, so the same notes are logged once per change.</param>
    internal bool ApplyFolderCompression(bool on, bool logRepeatedNotes = true)
    {
        if (!Ready)
            return true;
        IReadOnlyList<string> notes;
        try
        {
            notes = StorageCompressionFolders.Apply(Layout, on, compression, locks, isLocalFixed: StorageDestination.LocalFixedDrive, perLocation: true);
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            // The type only: an exception message may name a path.
            notes = [$"Folder compression was not applied ({exception.GetType().Name})."];
        }
        IReadOnlyList<string> before;
        lock (gate)
        {
            before = folderNotes;
            folderNotes = notes;
        }
        // r6 r3: a change left waiting for the record lock is retried for as long as it is pending; its retries log only new notes.
        if (logRepeatedNotes || !notes.SequenceEqual(before))
        {
            foreach (var note in notes)
                log("RSC storage: " + note);
        }
        return !notes.Contains(StorageCompressionFolders.LockBusyNote);
    }

    private void ReadPassRecord()
    {
        StorageCompressionRecord? read = null;
        try
        {
            if (StorageCompressionPass.Read(Layout, out var record) == StorageReadStatus.Read)
                read = record;
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
        }
        lock (gate)
            passRecord = read;
    }

    /// <summary>
    /// Unload: a running worker is cancelled and waited for within the 5 s
    /// bound. One still running after it keeps its lease until it reaches its
    /// next cancellation check and exits, and a reload in this game process
    /// is refused until then.
    /// </summary>
    internal void Shutdown()
    {
        if (shutDown)
            return;
        shutDown = true;
        stopping.Cancel();
        // One 5 s bound for every task this load started (r6 r2): the move, the legacy pass, the background worker and a
        // setting change are waited for together. An in-flight native call is never interrupted; a task still running after
        // the bound keeps its lease, and (ReleaseInUse) this load's storage holds, until it has wholly exited.
        var tasks = new[] { worker, passWorker, backgroundTask, setting?.Running }.Where(task => task is not null).Select(task => task!).ToArray();
        try
        {
            if (tasks.Length != 0)
                Task.WaitAll(tasks, UnloadWait);
        }
        catch (AggregateException)
        {
            // Each task reports its own failure where it can; the next load recovers (journal, open entries, a Running pass record).
        }
        if (worker is { IsCompleted: false })
            log("RSC storage: the move did not stop within the 5 s bound; a reload in this game process waits until it has.");
        if (passWorker is { IsCompleted: false })
            log("RSC storage: the compression pass did not stop within the 5 s bound (a file's native call may still be running); " +
                "a reload in this game process waits until it has.");
        if (tasks.Any(task => !task.IsCompleted && task != worker && task != passWorker))
            log("RSC storage: stored-file work did not stop within the 5 s bound (a file's native call may still be running); " +
                "this load's storage holds are kept until it has.");
    }

    /// <summary>
    /// S2: the last unload step, after the human hosts have detached any
    /// retained files: the shared in-use lock is released. If it was detached
    /// with retained files, it stays open until the game exits.
    /// </summary>
    internal void ReleaseInUse()
    {
        // r6: the slot, the root hold and the in-use hold protect the files the background worker and a setting change
        // may still touch. If either outlived the unload wait, they are released only when it has wholly exited.
        if (StorageDeferredRelease.After([backgroundTask, setting?.Running], ReleaseHolds))
            log("RSC storage: this load's storage holds are kept until its stored-file work has stopped.");
    }

    /// <summary>The slot, then the root hold, then the in-use hold; once.</summary>
    private void ReleaseHolds()
    {
        if (Interlocked.Exchange(ref released, 1) != 0)
            return;
        Interlocked.Exchange(ref slot, null)?.Dispose();
        Interlocked.Exchange(ref rootHold, null)?.Dispose();
        Interlocked.Exchange(ref inUse, null)?.Dispose();
    }

    /// <summary>
    /// r1: Penumbra's mod folder through its <c>GetModDirectory</c> read (the
    /// one already on the allowlist); null when Penumbra is not ready or
    /// reports none, so the root is refused rather than accepted unchecked.
    /// </summary>
    internal static Func<string?> PenumbraModFolder(IDalamudPluginInterface pluginInterface)
    {
        ArgumentNullException.ThrowIfNull(pluginInterface);
        var read = new Penumbra.Api.IpcSubscribers.GetModDirectory(pluginInterface);
        return () =>
        {
            try
            {
                return read.Invoke();
            }
            catch (Exception exception) when (exception is not OutOfMemoryException)
            {
                return null;
            }
        };
    }

    /// <summary>
    /// The folders a chosen root may not overlap: every plugin's settings, this
    /// plugin's installed files, Dalamud, and the game. A drive's root is never
    /// added (it would refuse the whole drive).
    /// </summary>
    internal static IReadOnlyList<string> ForbiddenRoots(IDalamudPluginInterface pluginInterface, string configDirectory)
    {
        ArgumentNullException.ThrowIfNull(pluginInterface);
        var found = new List<string>();
        void Add(string? folder)
        {
            if (string.IsNullOrWhiteSpace(folder) || !Path.IsPathFullyQualified(folder))
                return;
            var full = Path.TrimEndingDirectorySeparator(Path.GetFullPath(folder));
            if (!string.Equals(full, Path.TrimEndingDirectorySeparator(Path.GetPathRoot(full) ?? string.Empty), StringComparison.OrdinalIgnoreCase))
                found.Add(full);
        }
        try
        {
            Add(Path.GetDirectoryName(configDirectory));
            Add(pluginInterface.AssemblyLocation.DirectoryName);
            Add(Path.GetDirectoryName(typeof(IDalamudPluginInterface).Assembly.Location));
            var game = Path.GetDirectoryName(Environment.ProcessPath);
            Add(game);
            Add(Path.GetDirectoryName(game));
        }
        catch (Exception exception) when (exception is ArgumentException or IOException or NotSupportedException or UnauthorizedAccessException)
        {
        }
        return found;
    }
}

/// <summary>r6: a value read from disk at most once per interval, for Settings, which draws every frame.</summary>
internal sealed class StorageSnapshot<T>(TimeSpan interval)
{
    private readonly object sync = new();
    private DateTime readAt = DateTime.MinValue;
    private T value = default!;

    internal T Get(Func<T> read)
    {
        lock (sync)
        {
            var now = DateTime.UtcNow;
            if (now - readAt >= interval)
            {
                value = read();
                readAt = now;
            }
            return value;
        }
    }

    internal void Reset()
    {
        lock (sync)
            readAt = DateTime.MinValue;
    }

    private int refreshing;

    /// <summary>
    /// As <see cref="Get"/>, but a stale value is read again on the thread
    /// pool, never on the caller's thread: the caller gets the last value
    /// (<paramref name="initial"/> before the first read finishes).
    /// </summary>
    internal T GetInBackground(Func<T> read, T initial)
    {
        lock (sync)
        {
            if (readAt == DateTime.MinValue && refreshing == 0)
                value = initial;
            if (DateTime.UtcNow - readAt >= interval && Interlocked.CompareExchange(ref refreshing, 1, 0) == 0)
            {
                _ = Task.Run(() =>
                {
                    try
                    {
                        var next = read();
                        lock (sync)
                        {
                            value = next;
                            readAt = DateTime.UtcNow;
                        }
                    }
                    finally
                    {
                        Volatile.Write(ref refreshing, 0);
                    }
                });
            }
            return value;
        }
    }
}
