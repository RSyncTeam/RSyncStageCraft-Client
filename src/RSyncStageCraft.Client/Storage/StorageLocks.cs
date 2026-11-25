namespace RSyncStageCraft.Core.Storage;

/// <summary>
/// S2 (design r4, sections 5.5 and 5.6): one lock held by a load or a worker.
/// Disposing it releases it once; a hold detached with retained files is never
/// closed by this process (it stays open until the game exits).
/// </summary>
public abstract class StorageLockHold : IDisposable
{
    private int released;

    /// <summary>True for an exclusive hold of the in-use lock, or for the record lock.</summary>
    public abstract bool Exclusive { get; }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref released, 1) == 0)
            Release();
        GC.SuppressFinalize(this);
    }

    protected abstract void Release();
}

/// <summary>
/// S2: the two lock files in the settings folder. Every lock is tried and
/// never waited for, so two loads cannot deadlock. Null means held elsewhere
/// (or the lock file failed a check), and the caller then changes nothing.
/// </summary>
public interface IStorageLocks
{
    /// <summary>The in-use lock: shared by every load that composes the cache or store; exclusive for a move or a pass.</summary>
    StorageLockHold? TryInUse(bool exclusive);

    /// <summary>S2's record lock, for every change to S2's own records.</summary>
    StorageLockHold? TryRecord();
}

/// <summary>
/// S2: the lock files. <c>storage-in-use.lock</c> is opened shared
/// (read access, sharing read and write) or exclusive (read and write
/// access, sharing nothing); <c>storage-compression.lock</c> is opened
/// exclusive. Windows enforces the sharing across processes and between two
/// handles in one process, and closes a handle when its process ends, so a
/// crash leaves no stale lock. A lock file is created once (the one write
/// before a lock is held) and never deleted. Its path is checked for a link
/// before the open and the opened path again after it; while the handle is
/// open the file cannot be renamed or deleted (no delete sharing).
/// </summary>
public sealed class FileStorageLocks : IStorageLocks
{
    public const string InUseFile = "storage-in-use.lock";
    public const string RecordFile = "storage-compression.lock";

    private readonly StorageLayout layout;

    public FileStorageLocks(StorageLayout layout) => this.layout = layout ?? throw new ArgumentNullException(nameof(layout));

    public StorageLockHold? TryInUse(bool exclusive) => Open(Path.Combine(layout.ConfigDirectory, InUseFile), exclusive);

    public StorageLockHold? TryRecord() => Open(Path.Combine(layout.ConfigDirectory, RecordFile), exclusive: true);

    private StorageLockHold? Open(string path, bool exclusive)
    {
        try
        {
            // The settings folder is checked for a link along its path; the lock file itself (which exists after its first open) is
            // checked as a file: an existing lock file that is a link, a reparse point or a folder counts as held.
            if (layout.LinkInPath(layout.ConfigDirectory))
                return null;
            // The settings folder is created if it is missing (as S1's first install does), so a first load can lock.
            Directory.CreateDirectory(layout.ConfigDirectory);
            var before = new FileInfo(path);
            if (Directory.Exists(path) || before.Exists && (before.LinkTarget is not null || (before.Attributes & FileAttributes.ReparsePoint) != 0))
                return null;
            var stream = new FileStream(path, FileMode.OpenOrCreate, exclusive ? FileAccess.ReadWrite : FileAccess.Read,
                exclusive ? FileShare.None : FileShare.ReadWrite);
            try
            {
                var info = new FileInfo(path);
                if (info.LinkTarget is not null || (info.Attributes & (FileAttributes.ReparsePoint | FileAttributes.Directory)) != 0)
                {
                    stream.Dispose();
                    return null;
                }
            }
            catch
            {
                stream.Dispose();
                throw;
            }
            return new FileHold(stream, exclusive);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException or
            System.Security.SecurityException)
        {
            return null;
        }
    }

    private sealed class FileHold(FileStream stream, bool exclusive) : StorageLockHold
    {
        public override bool Exclusive => exclusive;

        internal FileStream Stream => stream;

        protected override void Release()
        {
            StorageInUseRetention.Forget(stream);
            try
            {
                // A handle detached with retained files is no longer closed here.
                stream.Dispose();
            }
            catch (Exception exception) when (exception is IOException or ObjectDisposedException)
            {
            }
        }
    }

    /// <summary>The stream behind a hold made here (for <see cref="StorageInUseRetention.Register"/>); null for any other hold.</summary>
    public static FileStream? StreamOf(StorageLockHold hold) => (hold as FileHold)?.Stream;
}

/// <summary>
/// S2 (design r4, section 5.6): a load's shared in-use handle stays with the
/// files C20 retains at unload. The load registers its shared handle here;
/// a <c>DetachAll</c> that retained anything detaches it with them, so it
/// stays open until the game exits. A detach that fails closes it and is
/// reported; the retention journal and its rule still protect the files.
/// </summary>
public static class StorageInUseRetention
{
    private static readonly object Gate = new();
    private static FileStream? current;

    public static void Register(FileStream stream)
    {
        ArgumentNullException.ThrowIfNull(stream);
        lock (Gate)
            current = stream;
    }

    internal static void Forget(FileStream stream)
    {
        lock (Gate)
        {
            if (ReferenceEquals(current, stream))
                current = null;
        }
    }

    /// <summary>Called by a <c>DetachAll</c> that retained at least one file.</summary>
    public static void DetachWithRetained(Func<FileStream, bool> detacher, Action<string> log, string prefix)
    {
        ArgumentNullException.ThrowIfNull(detacher);
        ArgumentNullException.ThrowIfNull(log);
        FileStream? stream;
        lock (Gate)
        {
            stream = current;
            current = null;
        }
        if (stream is null)
            return;
        bool detached;
        try
        {
            detached = detacher(stream);
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            detached = false;
        }
        if (detached)
        {
            log(prefix + "unload: the storage in-use lock stays held with the retained files until the game exits.");
            return;
        }
        try
        {
            stream.Dispose();
        }
        catch (Exception exception) when (exception is IOException or ObjectDisposedException)
        {
        }
        log(prefix + "unload: the storage in-use lock could not be kept with the retained files and was released; " +
            "the retention journal still refuses other game processes while this one runs.");
    }
}

/// <summary>Grants every lock; for callers and tests that run without lock files (the S1 tests' default).</summary>
public sealed class UnlockedStorage : IStorageLocks
{
    public static UnlockedStorage Instance { get; } = new();

    public StorageLockHold? TryInUse(bool exclusive) => new Granted(exclusive);

    public StorageLockHold? TryRecord() => new Granted(true);

    private sealed class Granted(bool exclusive) : StorageLockHold
    {
        public override bool Exclusive => exclusive;

        protected override void Release()
        {
        }
    }
}
