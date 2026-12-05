namespace RSyncStageCraft.Core.Storage;

/// <summary>
/// r6 (design section 4.2): a setting applied at once, off the framework
/// thread, one change at a time and always to the latest choice. A choice
/// made while another is being applied is applied next; an older choice never
/// finishes after a newer one. The apply step is told when it has been
/// superseded, so it can stop waiting (for a busy lock) and let the newer
/// choice run. <see cref="Running"/> is the task to wait for at unload.
/// </summary>
public sealed class StorageLatestChoice<T>
{
    private readonly object sync = new();
    private readonly Func<T, Func<bool>, CancellationToken, Task> apply;
    private readonly CancellationToken stopping;
    private readonly Action<Exception>? failed;
    private T latest = default!;
    private long version;
    private long applied;
    private Task? running;

    /// <param name="apply">Applies one choice; its second argument reports whether a newer choice was made since it began.</param>
    /// <param name="stopping">Unload: no new choice starts, and the apply step should end between its own steps.</param>
    /// <param name="failed">Called with an exception an apply step threw; the next choice is still applied.</param>
    public StorageLatestChoice(Func<T, Func<bool>, CancellationToken, Task> apply, CancellationToken stopping, Action<Exception>? failed = null)
    {
        this.apply = apply ?? throw new ArgumentNullException(nameof(apply));
        this.stopping = stopping;
        this.failed = failed;
    }

    /// <summary>The task applying choices now, or null when none is pending.</summary>
    public Task? Running
    {
        get
        {
            lock (sync)
                return running;
        }
    }

    /// <summary>Records <paramref name="value"/> as the latest choice and makes sure it is applied. False after unload began.</summary>
    public bool Set(T value)
    {
        lock (sync)
        {
            if (stopping.IsCancellationRequested)
                return false;
            latest = value;
            version++;
            running ??= Task.Run(LoopAsync);
            return true;
        }
    }

    private async Task LoopAsync()
    {
        while (true)
        {
            T value;
            long mine;
            lock (sync)
            {
                if (applied == version || stopping.IsCancellationRequested)
                {
                    // Ends inside the lock: a choice recorded after this point starts a new task.
                    running = null;
                    return;
                }
                value = latest;
                mine = version;
            }
            try
            {
                await apply(value, () =>
                {
                    lock (sync)
                        return version != mine;
                }, stopping).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (stopping.IsCancellationRequested)
            {
            }
            catch (Exception exception) when (exception is not OutOfMemoryException)
            {
                failed?.Invoke(exception);
            }
            lock (sync)
                applied = Math.Max(applied, mine);
        }
    }
}

/// <summary>
/// r6: releases a load's storage holds (its slot, root hold and in-use hold)
/// only after every task that may still touch stored files has wholly
/// exited, also when such a task outlived the unload wait.
/// </summary>
public static class StorageDeferredRelease
{
    /// <summary>
    /// Runs <paramref name="release"/> now when every keeper has ended,
    /// otherwise once all have (whether they ran to completion, failed or were
    /// cancelled). True when the release was deferred.
    /// </summary>
    public static bool After(IEnumerable<Task?> keepers, Action release)
    {
        ArgumentNullException.ThrowIfNull(keepers);
        ArgumentNullException.ThrowIfNull(release);
        var running = keepers.Where(task => task is { IsCompleted: false }).Select(task => task!).ToArray();
        if (running.Length == 0)
        {
            release();
            return false;
        }
        _ = Task.WhenAll(running).ContinueWith(_ => release(), CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
        return true;
    }
}
