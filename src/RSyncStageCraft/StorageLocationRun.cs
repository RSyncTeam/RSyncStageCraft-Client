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
/// </summary>
internal sealed class StorageLocationRun
{
    private static readonly TimeSpan UnloadWait = TimeSpan.FromSeconds(5);

    private readonly Action<string> log;
    private readonly CancellationTokenSource stopping = new();
    private readonly object gate = new();
    private readonly StorageMoveWorker? move;
    private readonly Task? worker;
    private string? pendingRoot;
    private bool hasPending;
    private string? moveText;
    private volatile bool shutDown;
    private StorageLockHold? inUse;

    internal StorageLocationRun(StorageLayout layout, HumanCatalogueProcess process, IReadOnlyList<string> forbidden, Func<string?> modFolder,
        Action<string> log)
    {
        Layout = layout ?? throw new ArgumentNullException(nameof(layout));
        Forbidden = forbidden ?? throw new ArgumentNullException(nameof(forbidden));
        ModFolder = modFolder ?? throw new ArgumentNullException(nameof(modFolder));
        this.log = log ?? throw new ArgumentNullException(nameof(log));
        var lease = new ProcessStorageMoveLease();
        StorageStartup startup;
        try
        {
            startup = StorageStartupResolver.Resolve(new StorageStartupContext(layout, process, lease, forbidden, modFolder, HumanSharedActorRun.HoldFolder,
                () => HumanCatalogueRetentionMarker.IsSet(process, out _), StorageDestination.LocalFixedDrive, StorageDestination.FreeBytes)
                {
                    JournalCleanup = StorageNative.JournalCleanup,
                    Locks = new FileStorageLocks(layout),
                });
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            // The type only: an exception message may name a path.
            startup = new StorageStartup(StorageStartupKind.Unavailable, null, null, null, null, null, false,
                [$"Saved looks and downloads are unavailable for this load: the storage location could not be checked ({exception.GetType().Name})."], []);
        }
        Startup = startup;
        // S2: a Ready load keeps its shared in-use lock for the whole load; it stays with any files retained at unload.
        if (startup is { Kind: StorageStartupKind.Ready, Hold: { } shared })
        {
            inUse = shared;
            if (FileStorageLocks.StreamOf(shared) is { } stream)
                StorageInUseRetention.Register(stream);
        }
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
                startup.Hold?.Dispose();
                moveText = $"The move was not started: {refusal}.";
                log("RSC storage: " + moveText);
            }
            else
            {
                // S2: the worker owns the exclusive in-use lock and releases it after the lease, when it has wholly exited.
                if (startup.Hold is { } exclusive)
                    begun.Own(exclusive);
                // The lease is already held; the worker releases it only when it has wholly exited.
                worker = Task.Run(async () =>
                {
                    var (_, text) = await begun.RunAsync(stopping.Token).ConfigureAwait(false);
                    if (!shutDown)
                        log("RSC storage: " + text);
                });
            }
        }
    }

    internal StorageLayout Layout { get; }

    /// <summary>The folders a destination may not overlap (besides the settings folder and the current root).</summary>
    internal IReadOnlyList<string> Forbidden { get; }

    /// <summary>r1: Penumbra's mod folder, read when a root is checked; null when Penumbra does not report one (the root is then refused).</summary>
    internal Func<string?> ModFolder { get; }

    internal StorageStartup Startup { get; }

    /// <summary>True when this load may compose appearances at <see cref="StorageStartup.CatalogueRoot"/> and <see cref="StorageStartup.CacheRoot"/>.</summary>
    internal bool Ready => Startup.Kind == StorageStartupKind.Ready;

    internal bool MoveRunning => worker is { IsCompleted: false };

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
        if (worker is null)
            return;
        try
        {
            if (!worker.Wait(UnloadWait))
                log("RSC storage: the move did not stop within the 5 s bound; a reload in this game process waits until it has.");
        }
        catch (AggregateException)
        {
            // Reported by the worker itself where it could be; the next load recovers from the journal.
        }
    }

    /// <summary>
    /// S2: the last unload step, after the human hosts have detached any
    /// retained files: the shared in-use lock is released. If it was detached
    /// with retained files, it stays open until the game exits.
    /// </summary>
    internal void ReleaseInUse() => Interlocked.Exchange(ref inUse, null)?.Dispose();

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
