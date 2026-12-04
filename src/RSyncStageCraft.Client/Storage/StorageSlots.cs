namespace RSyncStageCraft.Core.Storage;

/// <summary>r6 (design section 4.6, D-B): one load's slot, held for as long as the load uses the storage.</summary>
public abstract class StorageSlotHold : StorageLockHold
{
    /// <summary>The slot's byte, 0 to 63.</summary>
    public abstract int Slot { get; }

    public override bool Exclusive => false;
}

/// <summary>
/// r6 (design section 4.6, D-B): the per-load slots and the maintenance byte
/// in <c>storage-use-slots.lock</c>. Every lock is tried and never waited for.
/// </summary>
public interface IStorageSlots
{
    /// <summary>Locks one free slot; null when none is free now (or the lock file failed a check).</summary>
    StorageSlotHold? TryTakeSlot();

    /// <summary>Locks the maintenance byte; null when it is held elsewhere (or the lock file failed a check).</summary>
    StorageLockHold? TryMaintenance();

    /// <summary>True when any slot other than <paramref name="ownSlot"/> is held now, by any handle, this process included. Unreadable counts as true.</summary>
    bool OtherSlotsInUse(int ownSlot);
}

/// <summary>
/// r6 (design section 4.6): the lock file. Bytes 0 to 63 are the slots, byte
/// 64 the maintenance byte; these numbers are fixed. The file is created once,
/// with the same link and reparse checks as the other lock files, and always
/// opened with read and write sharing; the byte-range locks do the work.
/// Windows releases a process's byte-range locks when its handles close or
/// it ends. A slot handle kept with retained files keeps its slot until the
/// game exits.
/// </summary>
public sealed class FileStorageSlots : IStorageSlots
{
    public const int Slots = 64;
    public const int MaintenanceByte = 64;

    private readonly StorageLayout layout;

    public FileStorageSlots(StorageLayout layout) => this.layout = layout ?? throw new ArgumentNullException(nameof(layout));

    public StorageSlotHold? TryTakeSlot()
    {
        var stream = OpenFile();
        if (stream is null)
            return null;
        for (var slot = 0; slot < Slots; slot++)
        {
            if (TryLock(stream, slot))
                return new FileSlot(stream, slot);
        }
        stream.Dispose();
        return null;
    }

    public StorageLockHold? TryMaintenance()
    {
        var stream = OpenFile();
        if (stream is null)
            return null;
        if (TryLock(stream, MaintenanceByte))
            return new FileMaintenance(stream);
        stream.Dispose();
        return null;
    }

    public bool OtherSlotsInUse(int ownSlot)
    {
        using var stream = OpenFile();
        if (stream is null)
            return true;
        for (var slot = 0; slot < Slots; slot++)
        {
            if (slot == ownSlot)
                continue;
            if (!TryLock(stream, slot))
                return true;
            try
            {
                stream.Unlock(slot, 1);
            }
            catch (IOException)
            {
                return true;
            }
        }
        return false;
    }

    /// <summary>The stream behind a slot taken here (for <see cref="StorageInUseRetention.Register"/>); null for any other hold.</summary>
    public static FileStream? StreamOf(StorageSlotHold hold) => (hold as FileSlot)?.Stream;

    private FileStream? OpenFile()
    {
        try
        {
            if (layout.LinkInPath(layout.ConfigDirectory))
                return null;
            Directory.CreateDirectory(layout.ConfigDirectory);
            var path = layout.SlotsPath;
            var before = new FileInfo(path);
            if (Directory.Exists(path) || before.Exists && StorageFiles.IsLink(before))
                return null;
            var stream = new FileStream(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.ReadWrite);
            var after = new FileInfo(path);
            if (StorageFiles.IsLink(after) || (after.Attributes & FileAttributes.Directory) != 0)
            {
                stream.Dispose();
                return null;
            }
            return stream;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException or
            System.Security.SecurityException)
        {
            return null;
        }
    }

    private static bool TryLock(FileStream stream, long position)
    {
        try
        {
            stream.Lock(position, 1);
            return true;
        }
        catch (IOException)
        {
            return false;
        }
    }

    private sealed class FileSlot(FileStream stream, int slot) : StorageSlotHold
    {
        public override int Slot => slot;

        internal FileStream Stream => stream;

        protected override void Release()
        {
            StorageInUseRetention.Forget(stream);
            try
            {
                // Closing the handle releases its byte-range lock. A handle detached with retained files is no longer closed here.
                stream.Dispose();
            }
            catch (Exception exception) when (exception is IOException or ObjectDisposedException)
            {
            }
        }
    }

    private sealed class FileMaintenance(FileStream stream) : StorageLockHold
    {
        public override bool Exclusive => true;

        protected override void Release()
        {
            try
            {
                stream.Dispose();
            }
            catch (Exception exception) when (exception is IOException or ObjectDisposedException)
            {
            }
        }
    }
}

/// <summary>r6 (design section 4.6): a starting load's slot protocol.</summary>
public static class StorageSlotUse
{
    public const string NoSlot =
        "storage busy: no storage slot was free within 30 s (up to 64 loads, including reloads that kept files until the game exits, can use the storage at once)";

    public const string MaintenanceBusy = "storage busy: stored-file work in another game process did not pause within 30 s; try again in a moment";

    /// <summary>The 250 ms poll and the 30 s bound.</summary>
    public static readonly TimeSpan Poll = TimeSpan.FromMilliseconds(250);

    public static readonly TimeSpan Bound = TimeSpan.FromSeconds(30);

    /// <summary>
    /// A starting load first takes its slot, then locks and releases the
    /// maintenance byte, before it touches any stored file (the download
    /// cache's first read included). Each is polled every 250 ms for up to
    /// 30 s, off the framework thread. Null with the reason when the load
    /// must fail closed.
    /// </summary>
    public static StorageSlotHold? Begin(IStorageSlots slots, Action<TimeSpan> wait, Func<DateTime> utcNow, out string? refusal)
    {
        ArgumentNullException.ThrowIfNull(slots);
        ArgumentNullException.ThrowIfNull(wait);
        ArgumentNullException.ThrowIfNull(utcNow);
        var deadline = utcNow() + Bound;
        StorageSlotHold? slot;
        while ((slot = slots.TryTakeSlot()) is null)
        {
            if (utcNow() >= deadline)
            {
                refusal = NoSlot;
                return null;
            }
            wait(Poll);
        }
        deadline = utcNow() + Bound;
        while (true)
        {
            using (var maintenance = slots.TryMaintenance())
            {
                if (maintenance is not null)
                {
                    refusal = null;
                    return slot;
                }
            }
            if (utcNow() >= deadline)
            {
                slot.Dispose();
                refusal = MaintenanceBusy;
                return null;
            }
            wait(Poll);
        }
    }
}
