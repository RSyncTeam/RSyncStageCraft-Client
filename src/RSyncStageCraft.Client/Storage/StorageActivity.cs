using System.Collections.Concurrent;

namespace RSyncStageCraft.Core.Storage;

/// <summary>
/// r6 (design section 4.5): the one in-process storage activity gate. It
/// decides when the background worker may touch a stored file.
/// <list type="bullet">
/// <item>Foreground work (drawing or preparing a human, holding files, a
/// transfer, a capture, a cache write or eviction, "Clear unused", a move or a
/// copy) enters the gate. Entry never blocks: <see cref="TryEnter"/> is tried,
/// and <see cref="EnterAsync"/> is awaited off the framework thread. While the
/// worker holds a file, a foreground step is queued behind that one file and
/// continues as soon as it is closed.</item>
/// <item>The worker takes one file at a time (<see cref="TryTakeFile"/>), and
/// only when no foreground work is in the gate, so foreground work has priority.</item>
/// </list>
/// One gate serves the whole game process (<see cref="Shared"/>), so a worker
/// that outlived an unload still yields to the next load's foreground work.
/// </summary>
public sealed class StorageActivityGate
{
    private readonly object sync = new();
    private int foreground;
    private TaskCompletionSource? fileClosed;

    /// <summary>The game process's gate.</summary>
    public static StorageActivityGate Shared { get; } = new();

    /// <summary>Foreground steps in the gate now.</summary>
    public int Foreground
    {
        get
        {
            lock (sync)
                return foreground;
        }
    }

    /// <summary>True while the worker holds a file.</summary>
    public bool WorkerHoldsFile
    {
        get
        {
            lock (sync)
                return fileClosed is not null;
        }
    }

    /// <summary>A foreground step, if the worker holds no file now; otherwise null (queue the step and try again).</summary>
    public IDisposable? TryEnter()
    {
        lock (sync)
        {
            if (fileClosed is not null)
                return null;
            foreground++;
            return new Entry(this);
        }
    }

    /// <summary>
    /// A foreground step, waiting (asynchronously) only for the one file the
    /// worker holds, if any. Never call it on the framework thread with a
    /// blocking wait; await it.
    /// </summary>
    public async Task<IDisposable> EnterAsync(CancellationToken cancellationToken = default)
    {
        while (true)
        {
            Task closed;
            lock (sync)
            {
                if (fileClosed is null)
                {
                    foreground++;
                    return new Entry(this);
                }
                closed = fileClosed.Task;
            }
            await closed.WaitAsync(cancellationToken).ConfigureAwait(false);
        }
    }

    /// <summary>The worker's turn on one file, only while no foreground step is in the gate; null otherwise. Dispose it when the file is closed.</summary>
    public IDisposable? TryTakeFile()
    {
        lock (sync)
        {
            if (foreground != 0 || fileClosed is not null)
                return null;
            fileClosed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            return new FileTurn(this);
        }
    }

    private void Leave()
    {
        lock (sync)
            foreground--;
    }

    private void Release()
    {
        TaskCompletionSource? closed;
        lock (sync)
        {
            closed = fileClosed;
            fileClosed = null;
        }
        closed?.TrySetResult();
    }

    private sealed class Entry(StorageActivityGate gate) : IDisposable
    {
        private int released;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref released, 1) == 0)
                gate.Leave();
        }
    }

    private sealed class FileTurn(StorageActivityGate gate) : IDisposable
    {
        private int released;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref released, 1) == 0)
                gate.Release();
        }
    }
}

/// <summary>
/// r6 (design section 4.5): the stored files this game process holds or keeps,
/// by content hash: the saved-look store's holds, and the cache's leases and
/// held leases. The worker never touches a file named here. A hold detached
/// at unload with retained files is never removed, so it stays named until
/// the game exits.
/// </summary>
public static class StorageHeldFiles
{
    private static readonly ConcurrentDictionary<string, int> Counts = new(StringComparer.Ordinal);

    public static void Add(string hash)
    {
        ArgumentNullException.ThrowIfNull(hash);
        Counts.AddOrUpdate(hash, 1, (_, count) => count + 1);
    }

    public static void Remove(string hash)
    {
        ArgumentNullException.ThrowIfNull(hash);
        while (Counts.TryGetValue(hash, out var count))
        {
            if (count <= 1 ? Counts.TryRemove(new KeyValuePair<string, int>(hash, count)) : Counts.TryUpdate(hash, count - 1, count))
                return;
        }
    }

    public static bool Contains(string hash) => Counts.ContainsKey(hash);
}
