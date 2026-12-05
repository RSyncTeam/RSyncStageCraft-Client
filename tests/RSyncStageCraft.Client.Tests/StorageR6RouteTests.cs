using RSyncStageCraft.Core.Actors.Humans;
using RSyncStageCraft.Core.Storage;

namespace RSyncStageCraft.Tests;

/// <summary>
/// r6 r2 (Codex's review of the first candidate): complete routes through the
/// resolver, not only its helpers: a new installation's first load and each
/// interruption between its steps, a default data root that cannot be used
/// and the "Choose a data root" recovery, a copied settings folder's identity
/// recovery and take-over; and the unit regressions for the gate's
/// reservation, the latest-choice setting and the deferred release of holds.
/// </summary>
public sealed class StorageR6RouteTests : IDisposable
{
    private static readonly HumanCatalogueProcess GameA = new(5300, 638_000_000_000_000_021);
    private readonly string root = Path.Combine(Path.GetTempPath(), "rsc-r6-routes", Guid.NewGuid().ToString("N"));
    private readonly FakeLease lease = new();

    public void Dispose()
    {
        try
        {
            Directory.Delete(root, recursive: true);
        }
        catch (IOException)
        {
        }
        catch (UnauthorizedAccessException)
        {
        }
    }

    // ---------- 2.2: a new installation's first load, and each interruption ----------

    [Fact]
    public void ANewInstallationSetsUpItsDefaultDataRootAndWritesTheRecordLast()
    {
        var (layout, roots) = Installation("settings");
        var startup = Load(layout, roots);

        Assert.Equal(StorageStartupKind.Ready, startup.Kind);
        Assert.True(StorageLayout.SameRoot(roots.DefaultRoot, startup.ActiveRoot));
        Assert.Equal(StorageReadStatus.Read, StorageRootAccess.ReadOwner(roots.DefaultRoot, out var owner));
        Assert.Equal(startup.InstallId, owner);
        Assert.Equal(StorageReadStatus.Read, StorageFiles.Read(layout.CommitPath, out StorageCommitRecord? commit));
        Assert.Equal(1, commit!.Generation);
        Assert.Equal(StorageReadStatus.Read, StorageFiles.ReadCatalogueId(layout.Catalogue(roots.DefaultRoot), out var id));
        Assert.Equal(id, commit.CatalogueId);
        Assert.Empty(StorageFirstLoad.Unfinished(layout));
        Release(startup);
    }

    public enum Interruption
    {
        AttemptRecordedNoFolder,
        StagingPartial,
        StagingComplete,
        RenamedNoCatalogueId,
        CatalogueIdNoRecord,
    }

    [Theory]
    [InlineData(Interruption.AttemptRecordedNoFolder)]
    [InlineData(Interruption.StagingPartial)]
    [InlineData(Interruption.StagingComplete)]
    [InlineData(Interruption.RenamedNoCatalogueId)]
    [InlineData(Interruption.CatalogueIdNoRecord)]
    public void AFirstLoadInterruptedBetweenAnyTwoStepsIsResumedNotRepeated(Interruption at)
    {
        var (layout, roots) = Installation("settings");
        var id = InstallId(layout, roots);
        var parent = Path.GetDirectoryName(roots.DefaultRoot)!;
        var attemptId = StorageFiles.NewId();
        var staging = Path.Combine(parent, StorageFirstLoad.StagingName(roots.DefaultRoot, id, attemptId));
        string? catalogueId = null;
        // The state a crash leaves after each step (design section 2.2), written as the first load writes it.
        StorageFiles.Write(layout.FirstLoadPath, new StorageFirstLoadRecord(StorageFirstLoadRecord.CurrentFormat, id, roots.DefaultRoot, 0,
            StorageFirstLoadRecord.AttemptsPerTry, [new StorageFirstLoadAttempt(attemptId, staging, StorageFirstLoadState.Building)]));
        if (at != Interruption.AttemptRecordedNoFolder)
        {
            Directory.CreateDirectory(staging);
            Assert.True(StorageRootAccess.TryReplaceOwner(staging, id));
        }
        if (at >= Interruption.StagingComplete)
        {
            File.WriteAllBytes(Path.Combine(staging, FileStorageLocks.RootFile), []);
            Directory.CreateDirectory(Path.Combine(staging, StorageLayout.CatalogueFolder));
        }
        if (at >= Interruption.RenamedNoCatalogueId)
            Directory.Move(staging, roots.DefaultRoot);
        if (at == Interruption.CatalogueIdNoRecord)
        {
            catalogueId = StorageFiles.NewId();
            StorageFiles.WriteText(Path.Combine(layout.Catalogue(roots.DefaultRoot), StorageLayout.CatalogueIdFile), catalogueId);
        }

        var startup = Load(layout, roots);

        Assert.Equal(StorageStartupKind.Ready, startup.Kind);
        Assert.True(StorageLayout.SameRoot(roots.DefaultRoot, startup.ActiveRoot));
        Assert.Equal(id, startup.InstallId);
        Assert.Equal(StorageReadStatus.Read, StorageFiles.Read(layout.CommitPath, out StorageCommitRecord? commit));
        if (catalogueId is not null)
            Assert.Equal(catalogueId, commit!.CatalogueId);
        // A complete staging folder was renamed into place (resumed); a partial one was left in place and is only listed, with removal offered.
        if (at == Interruption.StagingComplete)
            Assert.False(Directory.Exists(staging));
        if (at == Interruption.StagingPartial)
        {
            Assert.True(Directory.Exists(staging));
            Assert.Contains(StorageFirstLoad.Unfinished(layout), attempt => attempt.Staging == staging);
            Assert.Null(StorageFirstLoad.RemovalRefusal(layout, id, staging));
        }
        Release(startup);
    }

    // ---------- 2.4: a default that cannot be used, and "Choose a data root" ----------

    [Fact]
    public void ADefaultOwnedByAnotherInstallationIsRefusedAndAChosenRootIsSetUpAtTheNextLoad()
    {
        var (layout, roots) = Installation("settings");
        Directory.CreateDirectory(roots.DefaultRoot);
        Assert.True(StorageRootAccess.TryReplaceOwner(roots.DefaultRoot, StorageFiles.NewId()));

        var refused = Load(layout, roots);
        Assert.Equal(StorageStartupKind.Unavailable, refused.Kind);
        Assert.Equal(StorageRootOffer.TakeOver, refused.RootIssue!.Offer);
        Assert.NotNull(refused.InstallId);
        Assert.Equal(StorageReadStatus.Absent, StorageFiles.Read(layout.CommitPath, out StorageCommitRecord? _));

        // Refused when chosen: a path overlapping the settings folder; recorded only: nothing is created at the chosen root.
        Assert.NotNull(StorageFirstLoad.ChooseRoot(layout, refused.InstallId!, Path.Combine(layout.ConfigDirectory, "data"), [], Mods, _ => true));
        var chosen = Path.Combine(root, "chosen-root");
        Assert.Null(StorageFirstLoad.ChooseRoot(layout, refused.InstallId!, chosen, [], Mods, _ => true));
        Assert.False(Directory.Exists(chosen));
        Assert.True(StorageLayout.SameRoot(chosen, StorageFirstLoad.Chosen(layout)));

        var startup = Load(layout, roots);
        Assert.Equal(StorageStartupKind.Ready, startup.Kind);
        Assert.True(StorageLayout.SameRoot(chosen, startup.ActiveRoot));
        Assert.Equal(StorageReadStatus.Read, StorageRootAccess.ReadOwner(chosen, out var owner));
        Assert.Equal(refused.InstallId, owner);
        // The other installation's default is untouched.
        Assert.False(Directory.Exists(Path.Combine(roots.DefaultRoot, StorageLayout.CatalogueFolder)));
        Release(startup);
    }

    [Fact]
    public void AChosenFirstRootThatHoldsSomethingElseIsOfferedForTheTakeOverAtTheLoadNotClaimed()
    {
        var (layout, roots) = Installation("settings");
        Directory.CreateDirectory(roots.DefaultRoot);
        File.WriteAllText(Path.Combine(roots.DefaultRoot, "someone-elses.txt"), "x");
        var refused = Load(layout, roots);
        Assert.Equal(StorageRootOffer.TakeOver, refused.RootIssue!.Offer);

        var chosen = Path.Combine(root, "busy-root");
        Directory.CreateDirectory(chosen);
        File.WriteAllText(Path.Combine(chosen, "notes.txt"), "x");
        Assert.Null(StorageFirstLoad.ChooseRoot(layout, refused.InstallId!, chosen, [], Mods, _ => true));

        var again = Load(layout, roots);
        Assert.Equal(StorageStartupKind.Unavailable, again.Kind);
        Assert.True(StorageLayout.SameRoot(chosen, again.RootIssue!.Root));
        Assert.Equal(StorageRootOffer.TakeOver, again.RootIssue.Offer);
        Assert.Contains("chosen data root", again.RootIssue.Reason);
        Assert.Equal(StorageReadStatus.Absent, StorageRootAccess.ReadOwner(chosen, out _));

        // The owner's take-over, then the next load uses it.
        Assert.Null(StorageRootAccess.Claim(layout, roots, again.InstallId!, chosen, takeOver: true, "take-over", []));
        var startup = Load(layout, roots);
        Assert.Equal(StorageStartupKind.Ready, startup.Kind);
        Assert.True(StorageLayout.SameRoot(chosen, startup.ActiveRoot));
        Assert.True(File.Exists(Path.Combine(chosen, "notes.txt")));
        Release(startup);
    }

    [Fact]
    public void AnEarlierSetupFolderCanStillBeRemovedAfterAnotherRootIsChosen()
    {
        var (layout, roots) = Installation("settings");
        var id = InstallId(layout, roots);
        var attemptId = StorageFiles.NewId();
        var staging = Path.Combine(Path.GetDirectoryName(roots.DefaultRoot)!, StorageFirstLoad.StagingName(roots.DefaultRoot, id, attemptId));
        StorageFiles.Write(layout.FirstLoadPath, new StorageFirstLoadRecord(StorageFirstLoadRecord.CurrentFormat, id, roots.DefaultRoot, 0,
            StorageFirstLoadRecord.AttemptsPerTry, [new StorageFirstLoadAttempt(attemptId, staging, StorageFirstLoadState.Building)]));
        Directory.CreateDirectory(staging);
        Assert.True(StorageRootAccess.TryReplaceOwner(staging, id));

        Assert.Null(StorageFirstLoad.ChooseRoot(layout, id, Path.Combine(root, "elsewhere"), [], Mods, _ => true));

        Assert.Contains(StorageFirstLoad.Unfinished(layout), attempt => attempt.Staging == staging);
        Assert.Null(StorageFirstLoad.RemovalRefusal(layout, id, staging));
        Assert.Null(StorageFirstLoad.Remove(layout, id, staging));
        Assert.False(Directory.Exists(staging));
    }

    // ---------- 2.1: a copied settings folder ----------

    [Fact]
    public void ACopiedSettingsFolderGetsANewIdNeedsTheTakeOverAndTheOriginalIsThenRefused()
    {
        var (original, roots) = Installation("settings");
        var first = Load(original, roots);
        Assert.Equal(StorageStartupKind.Ready, first.Kind);
        var originalId = first.InstallId!;
        Release(first);

        var copy = new StorageLayout(Path.Combine(root, "settings-copy"));
        CopyFolder(original.ConfigDirectory, copy.ConfigDirectory);
        var copyRoots = Roots(copy);

        var refused = Load(copy, copyRoots);
        Assert.Equal(StorageStartupKind.Unavailable, refused.Kind);
        Assert.NotEqual(originalId, refused.InstallId);
        Assert.Contains(StorageIdentity.InheritedRoots(copy), inherited => StorageLayout.SameRoot(inherited, roots.DefaultRoot));
        Assert.True(Directory.EnumerateFiles(copy.ConfigDirectory, StorageLayout.InstallIdPreviousPrefix + "*").Any());
        Assert.Equal(StorageRootOffer.TakeOver, refused.RootIssue!.Offer);

        // The original keeps using its root until the take-over.
        var stillOriginal = Load(original, roots);
        Assert.Equal(StorageStartupKind.Ready, stillOriginal.Kind);
        // The take-over is refused while the original holds the root.
        Assert.Equal(StorageRootAccess.InUseByAnother, StorageRootAccess.Claim(copy, copyRoots, refused.InstallId!, roots.DefaultRoot, takeOver: true, "take-over", []));
        Release(stillOriginal);

        Assert.Null(StorageRootAccess.Claim(copy, copyRoots, refused.InstallId!, roots.DefaultRoot, takeOver: true, "take-over", []));
        Assert.DoesNotContain(StorageIdentity.InheritedRoots(copy), inherited => StorageLayout.SameRoot(inherited, roots.DefaultRoot));
        var taken = Load(copy, copyRoots);
        Assert.Equal(StorageStartupKind.Ready, taken.Kind);
        Release(taken);

        var after = Load(original, roots);
        Assert.Equal(StorageStartupKind.Unavailable, after.Kind);
        Assert.Equal(StorageRootAccess.OwnedByAnother, after.RootIssue!.Reason);
        Assert.Equal(originalId, after.InstallId);
    }

    // ---------- 4.5: the gate's reservation ----------

    [Fact]
    public async Task AWaitingForegroundStepReservesTheGateSoTheWorkerCannotTakeAnotherFile()
    {
        var gate = new StorageActivityGate();
        var turn = gate.TryTakeFile();
        Assert.NotNull(turn);
        var entering = gate.EnterAsync();
        Assert.False(entering.IsCompleted);
        Assert.Equal(1, gate.Waiting);
        Assert.True(gate.ForegroundActive);

        turn!.Dispose();
        // Before the waiting step has resumed, the worker is refused: the step waits behind at most the one file.
        Assert.Null(gate.TryTakeFile());
        using (await entering)
        {
            Assert.Equal(0, gate.Waiting);
            Assert.Equal(1, gate.Foreground);
            Assert.Null(gate.TryTakeFile());
        }
        using (var next = gate.TryTakeFile())
            Assert.NotNull(next);
    }

    [Fact]
    public async Task ACancelledWaitingStepGivesUpItsReservation()
    {
        var gate = new StorageActivityGate();
        var turn = gate.TryTakeFile()!;
        using var cancel = new CancellationTokenSource();
        var entering = gate.EnterAsync(cancel.Token);
        Assert.Equal(1, gate.Waiting);
        cancel.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => entering);
        Assert.Equal(0, gate.Waiting);
        Assert.Equal(0, gate.Foreground);
        turn.Dispose();
        using var next = gate.TryTakeFile();
        Assert.NotNull(next);
    }

    // ---------- 4.2: the setting applied to the latest choice ----------

    [Fact]
    public async Task ADelayedOlderChoiceNeverFinishesAfterANewerOneAndOnlyTheLatestIsApplied()
    {
        var applied = new List<(bool Value, bool Superseded)>();
        var firstStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseFirst = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var stopping = new CancellationTokenSource();
        var choice = new StorageLatestChoice<bool>(async (value, superseded, _) =>
        {
            if (applied.Count == 0)
            {
                firstStarted.SetResult();
                await releaseFirst.Task;
            }
            lock (applied)
                applied.Add((value, superseded()));
        }, stopping.Token);

        Assert.True(choice.Set(true));
        await firstStarted.Task;
        Assert.True(choice.Set(false));
        Assert.True(choice.Set(true));
        Assert.True(choice.Set(false));
        var running = choice.Running;
        Assert.NotNull(running);
        releaseFirst.SetResult();
        await running!;

        // The "on" that was delayed knew it was superseded; only the latest choice ("off") was applied after it, and last.
        Assert.Equal(new List<(bool Value, bool Superseded)> { (true, true), (false, false) }, applied);
        Assert.Null(choice.Running);

        stopping.Cancel();
        Assert.False(choice.Set(true));
    }

    // ---------- unload: holds kept until work has exited ----------

    [Fact]
    public async Task HoldsAreReleasedOnlyAfterEveryKeeperHasExitedEvenAfterAFailure()
    {
        var released = 0;
        Assert.False(StorageDeferredRelease.After([null, Task.CompletedTask], () => released++));
        Assert.Equal(1, released);

        released = 0;
        var worker = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var setting = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Assert.True(StorageDeferredRelease.After([worker.Task, setting.Task], () => Interlocked.Increment(ref released)));
        await Task.Delay(50);
        Assert.Equal(0, released);
        worker.SetException(new IOException());
        await Task.Delay(50);
        Assert.Equal(0, released);
        setting.SetResult();
        Assert.True(SpinWait.SpinUntil(() => Volatile.Read(ref released) == 1, TimeSpan.FromSeconds(5)));
    }

    // ---------- helpers ----------

    private string? ModsFolder() => Path.Combine(root, "penumbra-mods");

    private Func<string?> Mods => ModsFolder;

    private (StorageLayout Layout, StorageRootContext Roots) Installation(string settings)
    {
        var layout = new StorageLayout(Path.Combine(root, settings));
        Directory.CreateDirectory(layout.ConfigDirectory);
        return (layout, Roots(layout));
    }

    /// <summary>Root coordination with the default root in the test folder (shared by every installation here), NTFS assumed.</summary>
    private StorageRootContext Roots(StorageLayout layout) =>
        new(Path.Combine(root, "RSyncStageCraft"), new FileStorageLocks(layout)) { Wait = _ => { }, SharedRetry = TimeSpan.Zero, IsNtfs = _ => true };

    private string InstallId(StorageLayout layout, StorageRootContext roots)
    {
        Assert.Null(StorageIdentity.Ensure(layout, roots, exclusive: true, [], out var id));
        return id!;
    }

    private StorageStartup Load(StorageLayout layout, StorageRootContext roots) =>
        StorageStartupResolver.Resolve(new StorageStartupContext(layout, GameA, lease, [], Mods, "hv6-shared", () => false, _ => true, _ => long.MaxValue / 4)
        {
            Locks = new FileStorageLocks(layout),
            Roots = roots,
        });

    private static void Release(StorageStartup startup)
    {
        startup.Hold?.Dispose();
        startup.RootHold?.Dispose();
        startup.RecordHold?.Dispose();
    }

    private static void CopyFolder(string from, string to)
    {
        Directory.CreateDirectory(to);
        foreach (var file in Directory.EnumerateFiles(from, "*", SearchOption.AllDirectories))
        {
            var target = Path.Combine(to, Path.GetRelativePath(from, file));
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            File.Copy(file, target);
        }
    }

    private sealed class FakeLease : IStorageMoveLease
    {
        public string? Value { get; set; }

        public string? Read() => Value;

        public void Write(string? value) => Value = value;
    }
}
