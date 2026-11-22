using System.Buffers;
using System.Security.Cryptography;
using RSyncStageCraft.Core.Actors.Humans;

namespace RSyncStageCraft.Core.Storage;

/// <summary>How a move worker ended.</summary>
public enum StorageMoveOutcome
{
    /// <summary>Committed and finished: the next load uses the new location.</summary>
    Finished,

    /// <summary>Cancelled (unload) before the rename or the commit; the next load recovers.</summary>
    Cancelled,

    /// <summary>A step failed; the journal stays at its last state and the next load recovers.</summary>
    Failed,
}

/// <summary>
/// S1: the copy worker. It runs off the framework thread at the load that
/// started it; appearances are composed only at a later load.
/// <list type="number">
/// <item><see cref="Begin"/> takes the lease synchronously, before any
/// parking or copying; <see cref="RunAsync"/> releases it in its
/// <c>finally</c>, only when the whole worker has exited.</item>
/// <item>Returning to a tombstoned default parks that copy first (P1 to P4).</item>
/// <item>Copying: the transaction marker first, then the catalogue id, the
/// retention journal if any, every stored file and every entry file, each
/// hashed while it is copied and flushed.</item>
/// <item>Verified: every copied file's size and SHA-256 again, then the copy
/// and the source listed read-only by the store, which must be identical.</item>
/// <item>The rename's intent, the rename, then Renamed.</item>
/// <item>The commit record (generation + 1); then Committed and the
/// idempotent <see cref="Finish"/>.</item>
/// </list>
/// Cancellation is checked between files and before the rename, the commit
/// and the finish. The source is only read.
/// </summary>
public sealed class StorageMoveWorker
{
    private const int BufferBytes = 81920;

    private readonly StorageLayout layout;
    private readonly IStorageMoveLease lease;
    private readonly string leaseValue;
    private readonly HumanCatalogueProcess process;
    private readonly string loadId;
    private int started;
    private volatile string progress = "Waiting to start.";

    private StorageMoveWorker(StorageLayout layout, StorageMovePlan plan, IStorageMoveLease lease, string leaseValue,
        HumanCatalogueProcess process, string loadId)
    {
        this.layout = layout;
        Plan = plan;
        this.lease = lease;
        this.leaseValue = leaseValue;
        this.process = process;
        this.loadId = loadId;
    }

    public StorageMovePlan Plan { get; }

    /// <summary>The worker's current step, for Settings, Storage. No path.</summary>
    public string Progress => progress;

    /// <summary>Test seam: called at each named interruption point; a throw stops the worker there, as a crash would.</summary>
    internal Action<string>? Checkpoint { get; set; }

    /// <summary>Takes the lease for <paramref name="plan"/>; null with a refusal when it is held or cannot be set.</summary>
    public static StorageMoveWorker? Begin(StorageLayout layout, StorageMovePlan plan, IStorageMoveLease lease, HumanCatalogueProcess process,
        string loadId, out string? refusal)
    {
        ArgumentNullException.ThrowIfNull(layout);
        ArgumentNullException.ThrowIfNull(plan);
        ArgumentNullException.ThrowIfNull(lease);
        refusal = null;
        if (StorageMoveLease.HeldByThisProcess(lease, process, out _))
        {
            refusal = StorageStartupResolver.LeaseBlocked;
            return null;
        }
        var value = StorageMoveLease.Value(plan.MoveId, process);
        if (!StorageMoveLease.TryTake(lease, value))
        {
            refusal = "the storage move's lease could not be set; the move was not started";
            return null;
        }
        return new StorageMoveWorker(layout, plan, lease, value, process, loadId);
    }

    /// <summary>The whole move. Never throws for a failed step; the lease is released when it returns.</summary>
    public async Task<(StorageMoveOutcome Outcome, string Text)> RunAsync(CancellationToken cancellationToken)
    {
        if (Interlocked.Exchange(ref started, 1) != 0)
            return (StorageMoveOutcome.Failed, "This move worker has already run.");
        try
        {
            var result = await RunStepsAsync(cancellationToken).ConfigureAwait(false);
            progress = result.Text;
            return result;
        }
        catch (OperationCanceledException)
        {
            progress = "The move was cancelled before it committed; the next load keeps the saved looks where they were.";
            return (StorageMoveOutcome.Cancelled, progress);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or StorageMoveException)
        {
            // The type and the step only: an exception message may name a path.
            progress = $"The move stopped ({(exception as StorageMoveException)?.Message ?? exception.GetType().Name}); " +
                "the next load recovers it and keeps the saved looks where they were unless it had committed.";
            return (StorageMoveOutcome.Failed, progress);
        }
        finally
        {
            StorageMoveLease.Release(lease, leaseValue);
        }
    }

    private async Task<(StorageMoveOutcome Outcome, string Text)> RunStepsAsync(CancellationToken cancellationToken)
    {
        var plan = Plan;
        var destination = plan.Destination;
        var staging = StorageLayout.Staging(destination, plan.MoveId);
        var journal = new StorageMoveJournal(StorageMoveJournal.CurrentFormat, plan.MoveId, plan.Source, destination, plan.DestinationRoot,
            plan.Park, plan.BaseGeneration, plan.CatalogueId, process.Id, process.StartTicksUtc, loadId, StorageMoveState.Copying, null);

        if (plan.Park)
        {
            // P1 to P4: the old, tombstoned default copy is parked; the active catalogue (a custom root) is not touched.
            var parked = layout.Parked(plan.MoveId);
            progress = "Parking the old default copy.";
            journal = journal with { State = StorageMoveState.Parking, Intent = new StorageMoveIntent(layout.DefaultCatalogue, parked) };
            StorageFiles.Write(layout.JournalPath, journal);
            Reach("park-journal");
            StorageFiles.WriteText(StorageLayout.ParkMarker(layout.DefaultCatalogue, plan.MoveId), plan.MoveId);
            Reach("park-marker");
            Directory.Move(layout.DefaultCatalogue, parked);
            Reach("park-renamed");
            journal = journal with { State = StorageMoveState.Parked, Intent = null };
            StorageFiles.Write(layout.JournalPath, journal);
            Reach("parked");
            if (Directory.Exists(layout.DefaultCatalogue) || File.Exists(layout.DefaultCatalogue))
                throw new StorageMoveException("the default folder is not free after parking");
        }
        cancellationToken.ThrowIfCancellationRequested();

        // 1. Copying.
        journal = journal with { State = StorageMoveState.Copying, Intent = null };
        StorageFiles.Write(layout.JournalPath, journal);
        Reach("copying");

        // 2. The copy, its transaction marker first.
        var inventory = Inventory(plan.Source);
        Directory.CreateDirectory(staging);
        if (!StorageFiles.IsPlainFolder(staging))
            throw new StorageMoveException("the staging folder is a link");
        StorageFiles.WriteText(StorageLayout.MoveMarker(staging, plan.MoveId), plan.MoveId);
        Reach("marker");
        Directory.CreateDirectory(Path.Combine(staging, "blobs"));
        Directory.CreateDirectory(Path.Combine(staging, "entries"));
        var copied = new List<(string Relative, long Size, string Hash)>(inventory.Count);
        foreach (var relative in inventory)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var (size, hash) = await CopyAsync(Path.Combine(plan.Source, relative), Path.Combine(staging, relative), cancellationToken).ConfigureAwait(false);
            copied.Add((relative, size, hash));
            progress = $"Copying: {copied.Count} of {inventory.Count} file(s).";
            Reach("file");
        }

        // 3. Verified: every file again, then the store's own read-only listing of both.
        progress = "Verifying the copy.";
        foreach (var (relative, size, hash) in copied)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var (copySize, copyHash) = await HashAsync(Path.Combine(staging, relative), cancellationToken).ConfigureAwait(false);
            if (copySize != size || copyHash != hash)
                throw new StorageMoveException("a copied file does not verify");
        }
        if (!SameListing(HumanCatalogueStore.ListReadOnly(plan.Source), HumanCatalogueStore.ListReadOnly(staging)))
            throw new StorageMoveException("the copy does not list as the source does");
        journal = journal with { State = StorageMoveState.Verified };
        StorageFiles.Write(layout.JournalPath, journal);
        Reach("verified");
        cancellationToken.ThrowIfCancellationRequested();

        // 4. The rename: the intent first. An empty destination folder (allowed by the checks) is removed so the rename can take its place.
        StorageFiles.TryRemoveEmptyFolder(destination);
        if (Directory.Exists(destination) || File.Exists(destination))
            throw new StorageMoveException("the destination is no longer free");
        journal = journal with { Intent = new StorageMoveIntent(staging, destination) };
        StorageFiles.Write(layout.JournalPath, journal);
        Reach("rename-intent");
        Directory.Move(staging, destination);
        Reach("renamed-unrecorded");
        journal = journal with { State = StorageMoveState.Renamed, Intent = null };
        StorageFiles.Write(layout.JournalPath, journal);
        Reach("renamed");
        cancellationToken.ThrowIfCancellationRequested();

        // 5. The commit: the record's rename is the only commit.
        var generation = plan.BaseGeneration + 1;
        StorageFiles.Write(layout.CommitPath, new StorageCommitRecord(StorageCommitRecord.CurrentFormat, generation, plan.DestinationRoot, plan.CatalogueId));
        Reach("committed-unrecorded");

        // 6. Committed, then the finish (also what recovery runs). Not cancelled any more: it is idempotent and short.
        journal = journal with { State = StorageMoveState.Committed };
        StorageFiles.Write(layout.JournalPath, journal);
        Reach("committed");
        Finish(layout, journal, generation, Checkpoint);
        return (StorageMoveOutcome.Finished,
            "The move finished. Reload the plugin to use saved looks at the new location; the old folder is kept, marked as moved, and never used again.");
    }

    /// <summary>
    /// Finishing a committed move, idempotently: each step checks first, so a
    /// crash at any point (after the marker was removed but before the journal
    /// was deleted included) is finished again at the next load. The tombstone
    /// goes into the source if it is not there yet; the marker is removed from
    /// the live catalogue if still there; the empty staging folder is removed;
    /// the journal is deleted; then a pending choice of this destination.
    /// </summary>
    internal static void Finish(StorageLayout layout, StorageMoveJournal journal, long generation, Action<string>? checkpoint)
    {
        var tombstone = Path.Combine(journal.Source, StorageLayout.TombstoneFile);
        if (StorageFiles.IsPlainFolder(journal.Source) && !File.Exists(tombstone))
            StorageFiles.Write(tombstone, new StorageTombstone(StorageTombstone.CurrentFormat, journal.MoveId, generation, journal.DestinationRoot));
        checkpoint?.Invoke("tombstone");
        StorageFiles.TryDeleteFile(StorageLayout.MoveMarker(journal.Destination, journal.MoveId));
        if (File.Exists(StorageLayout.MoveMarker(journal.Destination, journal.MoveId)))
            throw new StorageMoveException("the move marker could not be removed");
        checkpoint?.Invoke("marker-removed");
        StorageFiles.TryRemoveEmptyFolder(StorageLayout.StagingParent(journal.Destination, journal.MoveId));
        File.Delete(layout.JournalPath);
        checkpoint?.Invoke("journal-removed");
        if (StoragePending.Read(layout, out var pending) == StorageReadStatus.Read && StorageLayout.SameRoot(pending!.Root, journal.DestinationRoot))
            StorageFiles.TryDeleteFile(layout.PendingPath);
    }

    /// <summary>The bytes and number of files a move copies.</summary>
    internal static (long Bytes, int Files) Measure(string source)
    {
        var inventory = Inventory(source);
        return (inventory.Sum(relative => new FileInfo(Path.Combine(source, relative)).Length), inventory.Count);
    }

    /// <summary>
    /// What is copied, as paths relative to the catalogue: its id, the
    /// retention journal if present, every stored file and every entry file.
    /// Temporary files and anything else are not copied. A link anywhere refuses the move.
    /// </summary>
    internal static IReadOnlyList<string> Inventory(string source)
    {
        if (!StorageFiles.IsPlainFolder(source))
            throw new StorageMoveException("the saved looks folder is missing or a link");
        var found = new List<string>();
        if (StorageFiles.ReadCatalogueId(source, out _) != StorageReadStatus.Read)
            throw new StorageMoveException("the catalogue id cannot be read");
        found.Add(StorageLayout.CatalogueIdFile);
        var journal = new FileInfo(Path.Combine(source, HumanCatalogueJournal.FileName));
        if (journal.Exists)
        {
            if (StorageFiles.IsLink(journal))
                throw new StorageMoveException("a catalogue file is a link");
            found.Add(HumanCatalogueJournal.FileName);
        }
        foreach (var (folder, pattern) in new[] { ("blobs", "*.blob"), ("entries", "*.json") })
        {
            var path = Path.Combine(source, folder);
            if (!Directory.Exists(path))
                continue;
            if (!StorageFiles.IsPlainFolder(path))
                throw new StorageMoveException("a catalogue folder is a link");
            foreach (var file in Directory.EnumerateFiles(path, pattern).Order(StringComparer.Ordinal))
            {
                if (StorageFiles.IsLink(new FileInfo(file)))
                    throw new StorageMoveException("a catalogue file is a link");
                found.Add(Path.Combine(folder, Path.GetFileName(file)));
            }
        }
        return found;
    }

    private static bool SameListing(HumanCatalogueList source, HumanCatalogueList copy)
    {
        static string Line(HumanCatalogueListing entry) =>
            string.Join('\u001f', entry.Label, entry.ShortId, entry.CapturedUtc.UtcTicks, entry.GamePaths, entry.Files, entry.Bytes, entry.Outside,
                entry.Complete, entry.ProfileBones);
        return source.UnreadableEntries == copy.UnreadableEntries && source.OrphanFiles == copy.OrphanFiles && source.UsedBytes == copy.UsedBytes &&
            source.Entries.Select(Line).SequenceEqual(copy.Entries.Select(Line), StringComparer.Ordinal);
    }

    private static async Task<(long Size, string Hash)> CopyAsync(string from, string to, CancellationToken cancellationToken)
    {
        var buffer = ArrayPool<byte>.Shared.Rent(BufferBytes);
        try
        {
            await using var input = new FileStream(from, FileMode.Open, FileAccess.Read, FileShare.Read, BufferBytes,
                FileOptions.Asynchronous | FileOptions.SequentialScan);
            await using var output = new FileStream(to, FileMode.CreateNew, FileAccess.Write, FileShare.None, BufferBytes, FileOptions.Asynchronous);
            using var sha = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            long total = 0;
            int read;
            while ((read = await input.ReadAsync(buffer.AsMemory(0, BufferBytes), cancellationToken).ConfigureAwait(false)) > 0)
            {
                sha.AppendData(buffer, 0, read);
                await output.WriteAsync(buffer.AsMemory(0, read), cancellationToken).ConfigureAwait(false);
                total += read;
            }
            await output.FlushAsync(cancellationToken).ConfigureAwait(false);
            output.Flush(flushToDisk: true);
            return (total, Convert.ToHexString(sha.GetHashAndReset()));
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    private static async Task<(long Size, string Hash)> HashAsync(string file, CancellationToken cancellationToken)
    {
        var buffer = ArrayPool<byte>.Shared.Rent(BufferBytes);
        try
        {
            await using var input = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.Read, BufferBytes,
                FileOptions.Asynchronous | FileOptions.SequentialScan);
            using var sha = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            long total = 0;
            int read;
            while ((read = await input.ReadAsync(buffer.AsMemory(0, BufferBytes), cancellationToken).ConfigureAwait(false)) > 0)
            {
                sha.AppendData(buffer, 0, read);
                total += read;
            }
            return (total, Convert.ToHexString(sha.GetHashAndReset()));
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    private void Reach(string point) => Checkpoint?.Invoke(point);
}

/// <summary>A storage move step that cannot continue. The message names the step, never a path.</summary>
public sealed class StorageMoveException(string message) : Exception(message);
