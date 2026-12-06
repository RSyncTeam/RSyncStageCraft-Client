using System.Buffers;
using System.Security.Cryptography;
using RSyncStageCraft.Core.Appearance;
using RSyncStageCraft.Core.Storage;

namespace RSyncStageCraft.Core.Actors.Humans;

/// <summary>
/// BC7 brief r4: the texture converter, as the plugin binds it to Penumbra's
/// <c>ConvertTextureFile</c> (Penumbra.Api 5.15.1) with <c>Bc7Tex</c> and
/// mipmaps. The Client stays IPC-free; tests use a fake.
/// </summary>
public interface IHumanTextureConverter
{
    /// <summary>Null when a conversion can be started now; otherwise why not (P1: the save is refused with it).</summary>
    string? Unavailable();

    /// <summary>
    /// Starts one conversion of <paramref name="inputFile"/> into
    /// <paramref name="outputFile"/> (always a different path). May throw
    /// synchronously; the returned task ends when the conversion has finished
    /// or failed. It cannot be cancelled.
    /// </summary>
    Task Start(string inputFile, string outputFile);
}

/// <summary>Truthful progress: the current file's short name and the completed and total counts. No percentage and no estimate.</summary>
public sealed record HumanBc7Progress(string CurrentFile, int Completed, int Total);

/// <summary>What a BC7 save's capture needs besides the plan (memory only).</summary>
/// <param name="Session">The session the save captured; the lease takes its own use of it and stays bound to its root.</param>
/// <param name="Process">This game process, for the ownership record and the same-process sweep check.</param>
/// <param name="Detacher">Unload: keeps a handle open until the game exits (production: <see cref="HumanCatalogueHoldSet.DetachHandle"/>).</param>
/// <param name="BudgetBytes">The temporary budget across every workspace, kept ones included.</param>
/// <param name="FreeBytes">The free space at a folder (production: the volume's available bytes); null when unknown.</param>
public sealed record HumanBc7Context(
    IHumanTextureConverter Converter,
    StorageSession? Session,
    string CatalogueRoot,
    string CatalogueId,
    HumanCatalogueProcess Process,
    Func<FileStream, bool> Detacher,
    IProgress<HumanBc7Progress>? Progress = null,
    long BudgetBytes = HumanBc7Conversion.DefaultBudgetBytes,
    Func<string, long?>? FreeBytes = null)
{
    public override string ToString() => "BC7 context";
}

/// <summary>
/// A conversion's result: the plan to import (converted files read from the
/// workspace), the counts and the lease whose consumer hold the caller must
/// release after its last read of the workspace; or the refusal (no lease).
/// </summary>
/// <param name="Swept">The save's sweep of <c>convert/</c>, once it ran: what it removed and what it kept (reported by the capture).</param>
public sealed record HumanBc7Result(HumanCataloguePlan? Plan, string? Refusal, int Converted, int Kept, HumanBc7Lease? Lease,
    HumanBc7SweepResult? Swept = null)
{
    public override string ToString() => Refusal is null ? $"BC7: {Converted} converted, {Kept} kept" : "BC7 refused";
}

/// <summary>
/// BC7 brief r4, "Order within one save" steps 1 to 4, and "Publication
/// order": decides eligibility, creates the lease and the workspace, converts
/// one file at a time, validates each output, and re-hashes every converted
/// original before anything is imported. The returned lease's consumer hold
/// is the caller's: it is released only when the save no longer reads the
/// workspace (after the entry write, or after a refusal and its unwind).
/// </summary>
public static class HumanBc7Conversion
{
    /// <summary>B1 r1's 512 MiB, kept workspaces included.</summary>
    public const long DefaultBudgetBytes = 512L * 1024 * 1024;

    public const string BusyRefusal = "a texture conversion is still finishing";

    public const string ReloadRefusal =
        "a texture conversion from before RSC was reloaded may still hold files; BC7 is available again after the game restarts";

    private const int BufferBytes = 81920;

    /// <summary>
    /// Converts <paramref name="plan"/>'s eligible textures. With nothing
    /// eligible, the plan is returned unchanged with no lease and no converter
    /// call (a normal skip). Any failure after that refuses (P1): a file is
    /// never silently kept unconverted.
    /// </summary>
    public static async Task<HumanBc7Result> ConvertAsync(HumanCataloguePlan plan, HumanBc7Context context, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(plan);
        ArgumentNullException.ThrowIfNull(context);
        // A refusal carries no lease: the refused save reads nothing more, so its consumer hold is released below.
        HumanBc7Result Refuse(string refusal) => new(null, refusal, 0, 0, null);

        // Step 1: E1, by every game path, then by each file's own header.
        var pathEligible = HumanBc7Eligibility.PathEligibleFiles(plan.Paths);
        var candidates = new List<(AppearanceBlobRef Blob, string Source, HumanTexHeader Header, string Name)>();
        foreach (var (blob, source) in plan.Files)
        {
            if (!pathEligible.Contains(blob.Hash))
                continue;
            if (ReadHeader(source, out var length) is { } header && length == blob.Size && HumanTexFile.SourceProblem(header, length) is null)
                candidates.Add((blob, source, header, ShortName(plan, blob)));
        }
        var notConverted = plan.Files.Count - candidates.Count;
        if (candidates.Count == 0)
            return new HumanBc7Result(plan, null, 0, notConverted, null);

        // P1: a required conversion that cannot run refuses the save.
        if (context.Converter.Unavailable() is { } unavailable)
            return Refuse(unavailable);
        // A lease detached at an earlier unload of this game process may still be written by Penumbra, on any root.
        if (HumanBc7Gate.DetachedInThisProcess)
            return Refuse(ReloadRefusal);
        if (!HumanBc7Gate.TryReserve())
            return Refuse(BusyRefusal);
        HumanBc7Lease? lease = null;
        var handedOver = false;
        try
        {
            var convertFolder = HumanBc7Workspaces.Folder(context.CatalogueRoot);
            if (StorageFiles.LinkInPath(context.CatalogueRoot) || !StorageFiles.IsPlainFolder(context.CatalogueRoot))
                return Refuse("the saved looks folder is not a plain folder");
            Directory.CreateDirectory(convertFolder);
            // The sweep first: settled workspaces go, and a lease this game process kept from an earlier load refuses BC7.
            var swept = HumanBc7Workspaces.Sweep(convertFolder, context.CatalogueId, context.Process);
            if (swept.HeldByThisProcess)
                return Refuse(ReloadRefusal);

            lease = CreateLease(convertFolder, context);
            if (lease is null)
                return Refuse("the conversion workspace could not be created");
            HumanBc7Gate.Attach(lease);

            var converted = new Dictionary<ContentHash, (AppearanceBlobRef Blob, string Output)>();
            for (var index = 0; index < candidates.Count; index++)
            {
                // Cancel stops before the next file.
                cancellationToken.ThrowIfCancellationRequested();
                var (blob, source, header, name) = candidates[index];
                context.Progress?.Report(new HumanBc7Progress(name, index, candidates.Count));
                // Note 4: the budget and free space, before the next copy and output are written (kept workspaces included).
                var needed = blob.Size + HumanTexFile.MaximumOutputBytes;
                if (HumanBc7Workspaces.BytesIn(convertFolder) + needed > context.BudgetBytes)
                    return Refuse("the conversion workspace is full; restart the game to release it");
                if (context.FreeBytes?.Invoke(convertFolder) is { } free && free < needed)
                    return Refuse("there is not enough free disk space for the conversion");

                var input = HumanBc7Workspaces.InputPath(lease.Workspace, index);
                var output = HumanBc7Workspaces.OutputPath(lease.Workspace, index);
                if (!await CopyVerifiedAsync(source, input, blob, cancellationToken).ConfigureAwait(false))
                    return Refuse("a mod file changed during the capture");

                // Note 1: the native writer's hold is taken before the converter is invoked.
                if (lease.TryAddNative() is not { } native)
                    return Refuse("the conversion was stopped");
                Task task;
                try
                {
                    task = context.Converter.Start(input, output) ?? Task.FromException(new InvalidOperationException("no task"));
                }
                catch (Exception exception) when (exception is not OutOfMemoryException)
                {
                    // A synchronous throw: nothing is running, so the native hold ends now.
                    native.Dispose();
                    return Refuse($"Penumbra could not convert a texture ({exception.GetType().Name})");
                }
                // The hold ends when the task ends, however it ends. Exactly once (the holder releases once). An already-completed
                // task releases it here; otherwise on the thread pool, so a settlement's file work never runs on the thread that
                // completed Penumbra's task (it may be the framework thread).
                if (task.IsCompleted)
                    native.Dispose();
                else
                    _ = task.ContinueWith(static (_, state) => ((IDisposable)state!).Dispose(), native, CancellationToken.None,
                        TaskContinuationOptions.None, TaskScheduler.Default);
                try
                {
                    await task.WaitAsync(cancellationToken).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    throw;
                }
                catch (Exception exception) when (exception is not OutOfMemoryException)
                {
                    return Refuse($"Penumbra could not convert a texture ({exception.GetType().Name})");
                }

                // Validation reads the output while the consumer still holds the lease.
                if (ReadHeader(output, out var outputLength) is not { } outputHeader)
                    return Refuse("Penumbra's converted texture could not be read");
                if (HumanTexFile.OutputProblem(header, outputHeader, outputLength) is { } problem)
                    return Refuse($"Penumbra's converted texture is not valid: {problem}");
                if (outputLength > AppearanceLimits.MaximumBlobBytes)
                    return Refuse("Penumbra's converted texture is too large");
                var hashed = await HashAsync(output, cancellationToken).ConfigureAwait(false);
                if (hashed is null || hashed.Size != outputLength)
                    return Refuse("Penumbra's converted texture could not be read");
                converted[blob.Hash] = (hashed, output);
                context.Progress?.Report(new HumanBc7Progress(name, index + 1, candidates.Count));
            }

            // Step 4: every converted original is re-hashed before any import.
            foreach (var (blob, source, _, _) in candidates)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var again = await HashAsync(source, cancellationToken).ConfigureAwait(false);
                if (again is null || again != blob)
                    return Refuse("a mod file changed during the capture");
            }
            handedOver = true;
            return new HumanBc7Result(Converted(plan, converted), null, converted.Count, notConverted, lease, swept);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return Refuse($"the conversion workspace could not be used ({exception.GetType().Name})");
        }
        finally
        {
            // A save that ends before it has a lease frees the reservation; one with a lease frees it when the lease is settled.
            if (lease is null)
                HumanBc7Gate.Free(null);
            // A refusal, a cancellation or a failure here: nothing reads the workspace any more, so the consumer's hold ends.
            // A running native writer keeps the lease until its task ends. On success the caller releases it after the entry write.
            else if (!handedOver)
                lease.Consumer.Dispose();
        }
    }

    /// <summary>
    /// "Publication order": the lock created new and shared, its ownership
    /// record written and flushed, then the workspace folder (which must not
    /// exist), then <c>owner.json</c> (Converting). Null on any failure; what
    /// was created is left to the sweep.
    /// </summary>
    private static HumanBc7Lease? CreateLease(string convertFolder, HumanBc7Context context)
    {
        var id = StorageFiles.NewId();
        var hold = FileStorageLocks.TryCreateNewShared(HumanBc7Workspaces.LockPath(convertFolder, id));
        if (hold is null)
            return null;
        var ownership = new HumanBc7Ownership(HumanBc7Ownership.CurrentFormat, id, context.CatalogueId, context.Process.Id,
            context.Process.StartTicksUtc);
        StorageSessionUse? use = null;
        try
        {
            if (!HumanBc7Workspaces.WriteOwnership(hold, ownership))
            {
                hold.Dispose();
                return null;
            }
            if (context.Session is { } session)
            {
                // The lease's own use: it keeps the captured root's session (and its root hold) until the lease is settled.
                use = session.TryUse();
                if (use is null)
                {
                    hold.Dispose();
                    return null;
                }
            }
            var workspace = HumanBc7Workspaces.WorkspacePath(convertFolder, id);
            if (Directory.Exists(workspace) || File.Exists(workspace))
            {
                use?.Dispose();
                hold.Dispose();
                return null;
            }
            Directory.CreateDirectory(workspace);
            HumanBc7Workspaces.WriteOwnerState(workspace, new HumanBc7OwnerState(HumanBc7OwnerState.CurrentFormat, id, context.CatalogueId,
                context.Process.Id, context.Process.StartTicksUtc, HumanBc7OwnerState.Converting));
            return new HumanBc7Lease(hold, use, convertFolder, ownership, context.Detacher, settled => HumanBc7Gate.Free(settled));
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            use?.Dispose();
            hold.Dispose();
            return null;
        }
    }

    /// <summary>The plan with each converted file's game paths pointing at its converted blob, read from the workspace.</summary>
    private static HumanCataloguePlan Converted(HumanCataloguePlan plan, IReadOnlyDictionary<ContentHash, (AppearanceBlobRef Blob, string Output)> converted)
    {
        var paths = plan.Paths.Select(path => path.Blob is { } text && ContentHash.TryParse(text, out var hash) && converted.TryGetValue(hash, out var to)
            ? path with { Blob = to.Blob.Hash.Value }
            : path).ToList();
        var files = plan.Files.Select(file => converted.TryGetValue(file.Blob.Hash, out var to) ? (Blob: to.Blob, Source: to.Output) : file)
            .DistinctBy(file => file.Blob.Hash).OrderBy(file => file.Blob.Hash.Value, StringComparer.Ordinal).ToList();
        var counts = plan.Counts with { Files = files.Count, Bytes = files.Sum(file => file.Blob.Size) };
        return plan with { Paths = paths, Files = files, Counts = counts };
    }

    /// <summary>The first eligible game path's file name, for progress (never a local path).</summary>
    private static string ShortName(HumanCataloguePlan plan, AppearanceBlobRef blob)
    {
        var gamePath = plan.Paths.Where(path => path.Blob == blob.Hash.Value).Select(path => path.GamePath).Order(StringComparer.Ordinal).FirstOrDefault();
        return gamePath is null ? blob.Hash.Value[..8] : gamePath[(gamePath.LastIndexOf('/') + 1)..];
    }

    /// <summary>The header of <paramref name="file"/> and its length, or null when it cannot be read.</summary>
    private static HumanTexHeader? ReadHeader(string file, out long length)
    {
        length = 0;
        try
        {
            var info = new FileInfo(file);
            if (!info.Exists || StorageFiles.IsLink(info))
                return null;
            using var stream = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.Read);
            length = stream.Length;
            var header = new byte[HumanTexFile.HeaderBytes];
            if (length < header.Length)
                return null;
            stream.ReadExactly(header);
            return HumanTexFile.ReadHeader(header);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            return null;
        }
    }

    /// <summary>Copies <paramref name="source"/> to the new file <paramref name="target"/>, hashing as it goes; false when the copy is not <paramref name="expected"/>.</summary>
    private static async Task<bool> CopyVerifiedAsync(string source, string target, AppearanceBlobRef expected, CancellationToken cancellationToken)
    {
        var buffer = ArrayPool<byte>.Shared.Rent(BufferBytes);
        try
        {
            await using var input = new FileStream(source, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, BufferBytes,
                FileOptions.Asynchronous | FileOptions.SequentialScan);
            await using var output = new FileStream(target, FileMode.CreateNew, FileAccess.Write, FileShare.None, BufferBytes, FileOptions.Asynchronous);
            using var sha = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            long total = 0;
            int read;
            while ((read = await input.ReadAsync(buffer.AsMemory(0, BufferBytes), cancellationToken).ConfigureAwait(false)) > 0)
            {
                total += read;
                if (total > expected.Size)
                    return false;
                sha.AppendData(buffer, 0, read);
                await output.WriteAsync(buffer.AsMemory(0, read), cancellationToken).ConfigureAwait(false);
            }
            await output.FlushAsync(cancellationToken).ConfigureAwait(false);
            return total == expected.Size &&
                ContentHash.TryParse(Convert.ToHexString(sha.GetHashAndReset()).ToLowerInvariant(), out var hash) && hash == expected.Hash;
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    /// <summary>The file's content hash and size, or null when it cannot be read (or is empty, or over the limit).</summary>
    private static async Task<AppearanceBlobRef?> HashAsync(string file, CancellationToken cancellationToken)
    {
        var buffer = ArrayPool<byte>.Shared.Rent(BufferBytes);
        try
        {
            await using var stream = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, BufferBytes,
                FileOptions.Asynchronous | FileOptions.SequentialScan);
            using var sha = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            long total = 0;
            int read;
            while ((read = await stream.ReadAsync(buffer.AsMemory(0, BufferBytes), cancellationToken).ConfigureAwait(false)) > 0)
            {
                total += read;
                if (total > AppearanceLimits.MaximumBlobBytes)
                    return null;
                sha.AppendData(buffer, 0, read);
            }
            if (total == 0 || !ContentHash.TryParse(Convert.ToHexString(sha.GetHashAndReset()).ToLowerInvariant(), out var hash))
                return null;
            return new AppearanceBlobRef(hash, total);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            return null;
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }
}
