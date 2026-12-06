using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;
using RSyncStageCraft.Core.Actors.Humans;
using RSyncStageCraft.Core.Appearance;
using RSyncStageCraft.Core.Storage;

namespace RSyncStageCraft.Tests;

/// <summary>
/// BC7 brief r4 (owner approval 2026-12-06 07:29:01Z: E1, P1, L1, V1):
/// eligibility, TEX validation, the lease and its cleanup, and the save's
/// conversion with a fake converter. Synthetic files only: no game, no IPC,
/// no Penumbra and no real texture. The lease-lock checks open real files with
/// real sharing; Windows enforces the sharing (the CI test job runs on
/// windows-2022), so the checks that need Windows' refusals return early elsewhere.
/// One class, so the process-wide one-BC7-save gate is never shared between
/// tests running in parallel.
/// </summary>
public sealed class HumanBc7Tests : IDisposable
{
    private const string Base = "chara/equipment/e0001/texture/v01_c0101e0001_top_base.tex";
    private const string Diffuse = "chara/accessory/a0001/texture/v01_c0101a0001_ear_d.tex";
    private const string Normal = "chara/equipment/e0001/texture/v01_c0101e0001_top_norm.tex";
    private const string Model = "chara/equipment/e0001/model/c0101e0001_top.mdl";
    private const string CatalogueId = "0123456789abcdef0123456789abcdef";

    private static readonly HumanCatalogueProcess ThisProcess = new(Environment.ProcessId, 638_000_000_000_000_000);
    private static readonly HumanCatalogueVersions Versions = new("2026.01.01.0000.0000", "1.0.0.0", "1.0.0.0", null);
    private static readonly DateTimeOffset Now = new(2026, 1, 2, 3, 4, 5, TimeSpan.Zero);

    private readonly string root = Path.Combine(Path.GetTempPath(), "rsc-bc7", Guid.NewGuid().ToString("N"));
    private readonly string mods;
    private readonly string catalogue;
    private readonly string convert;
    private readonly List<FileStream> kept = [];

    public HumanBc7Tests()
    {
        HumanBc7Gate.ResetForTests();
        mods = Path.Combine(root, "mods");
        catalogue = Path.Combine(root, "catalogue");
        convert = HumanBc7Workspaces.Folder(catalogue);
        Directory.CreateDirectory(mods);
        Directory.CreateDirectory(catalogue);
    }

    public void Dispose()
    {
        foreach (var stream in kept)
            stream.Dispose();
        HumanBc7Gate.ResetForTests();
        try
        {
            Directory.Delete(root, recursive: true);
        }
        catch (IOException)
        {
        }
    }

    // ---------- E1: game paths ----------

    [Theory]
    [InlineData(Base, true)]
    [InlineData(Diffuse, true)]
    [InlineData("chara/equipment/e9999/texture/v01_c1801e9999_dwn_d.tex", true)]
    [InlineData(Normal, false)]
    [InlineData("chara/equipment/e0001/texture/v01_c0101e0001_top_mask.tex", false)]
    [InlineData("chara/equipment/e0001/texture/v01_c0101e0001_top_id.tex", false)]
    [InlineData("chara/equipment/e0001/texture/v01_c0101e0001_top_s.tex", false)]
    [InlineData("chara/human/c0101/obj/body/b0001/texture/c0101b0001_base.tex", false)]
    [InlineData("chara/weapon/w0101/obj/body/b0001/texture/v01_w0101b0001_d.tex", false)]
    [InlineData("chara/equipment/e0001/texture/V01_C0101E0001_TOP_BASE.TEX", false)]
    [InlineData("chara/equipment/e001/texture/v01_c0101e0001_top_base.tex", false)]
    [InlineData("chara/equipment/e0001/texture/sub/v01_top_base.tex", false)]
    [InlineData("chara/equipment/e0001/texture/v01_c0101e0001_top_base.tex.bak", false)]
    [InlineData("", false)]
    [InlineData(null, false)]
    public void OnlyGearAndAccessoryColourMapsAreEligibleGamePaths(string? gamePath, bool eligible) =>
        Assert.Equal(eligible, HumanBc7Eligibility.IsEligibleGamePath(gamePath));

    [Fact]
    public void AFileAlsoMappedToAnIneligibleGamePathIsNotEligible()
    {
        var shared = new string('a', 64);
        var alone = new string('b', 64);
        var paths = new List<HumanCataloguePath>
        {
            new(Base, shared, null),
            new(Normal, shared, null),
            new(Diffuse, alone, null),
            new(Model, null, "chara/equipment/e0002/model/c0101e0002_top.mdl"),
        };

        var eligible = HumanBc7Eligibility.PathEligibleFiles(paths);

        Assert.Equal(new[] { alone }, eligible.Select(hash => hash.Value).ToArray());
    }

    // ---------- TEX validation ----------

    [Theory]
    [InlineData(HumanTexFile.FormatB8G8R8A8, 256, 256, 9)]
    [InlineData(HumanTexFile.FormatB8G8R8X8, 512, 128, 1)]
    [InlineData(HumanTexFile.FormatB8G8R8A8, 4096, 4096, 13)]
    [InlineData(HumanTexFile.FormatB8G8R8A8, 4, 4, 3)]
    public void AnUncompressedPlain2DTextureIsAnEligibleSource(uint format, int width, int height, int mips)
    {
        var bytes = Tex(format, width, height, mips);
        Assert.Null(HumanTexFile.SourceProblem(HumanTexFile.ReadHeader(bytes)!, bytes.LongLength));
    }

    [Theory]
    [InlineData(0x3420u)] // BC1
    [InlineData(0x3431u)] // BC3
    [InlineData(0x6120u)] // BC4
    [InlineData(0x6230u)] // BC5
    [InlineData(0x6330u)] // BC6H
    [InlineData(HumanTexFile.FormatBc7)]
    [InlineData(0x2460u)] // R16G16B16A16F
    [InlineData(0x1130u)] // L8
    [InlineData(0x0u)]
    public void ABlockCompressedOrUnknownFormatIsKeptAsItIs(uint format)
    {
        var header = Header(HumanTexFile.TextureType2D, format, 64, 64, 1, 1, 0, [0, 0, 0], [80]);
        Assert.Equal("not an uncompressed 32-bit colour texture", HumanTexFile.SourceProblem(HumanTexFile.ReadHeader(header)!, 80 + 64 * 64 * 4));
    }

    [Fact]
    public void TheMipBytesTopBitIsAFlagNotACount()
    {
        var bytes = Tex(HumanTexFile.FormatB8G8R8A8, 16, 16, 2);
        bytes[14] |= 0x80;
        var header = HumanTexFile.ReadHeader(bytes)!;
        Assert.Equal(2, header.MipCount);
        Assert.True(header.MipUnknownFlag);
        Assert.Null(HumanTexFile.SourceProblem(header, bytes.LongLength));
    }

    [Theory]
    [InlineData("type")]
    [InlineData("cube")]
    [InlineData("array")]
    [InlineData("depth")]
    [InlineData("not-power")]
    [InlineData("too-large")]
    [InlineData("too-small")]
    [InlineData("no-mips")]
    [InlineData("too-many-mips")]
    [InlineData("lod")]
    [InlineData("first-offset")]
    [InlineData("gap")]
    [InlineData("unused-offset")]
    [InlineData("short")]
    [InlineData("long")]
    public void AMalformedSourceIsNotEligible(string flaw)
    {
        var (width, height, mips) = flaw switch
        {
            "not-power" => (96, 64, 1),
            "too-large" => (8192, 4, 1),
            "too-small" => (2, 2, 1),
            "too-many-mips" => (16, 16, 6),
            _ => (16, 16, 2),
        };
        var bytes = Tex(HumanTexFile.FormatB8G8R8A8, width, height, mips);
        var length = bytes.LongLength;
        switch (flaw)
        {
            case "type":
                BinaryPrimitives.WriteUInt32LittleEndian(bytes, 0x1000000); // 3D
                break;
            case "cube":
                BinaryPrimitives.WriteUInt32LittleEndian(bytes, HumanTexFile.TextureType2D | 0x2000000);
                break;
            case "array":
                bytes[15] = 2;
                break;
            case "depth":
                BinaryPrimitives.WriteUInt16LittleEndian(bytes.AsSpan(12), 2);
                break;
            case "no-mips":
                bytes[14] = 0;
                break;
            case "lod":
                BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(20), 2);
                break;
            case "first-offset":
                BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(28), 96);
                break;
            case "gap":
                BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(32), 80 + 16 * 16 * 4 + 16);
                break;
            case "unused-offset":
                BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(40), 4);
                break;
            case "short":
                length--;
                break;
            case "long":
                length++;
                break;
        }
        Assert.NotNull(HumanTexFile.SourceProblem(HumanTexFile.ReadHeader(bytes)!, length));
    }

    [Fact]
    public void AHeaderShorterThan80BytesIsNotRead() => Assert.Null(HumanTexFile.ReadHeader(new byte[79]));

    [Theory]
    [InlineData(1, 9)]
    [InlineData(9, 1)]
    public void AValidBc7OutputMayHaveItsOwnMipCount(int sourceMips, int outputMips)
    {
        // The mip count checked is the one the output actually has (within bounds), whatever the source had.
        var source = HumanTexFile.ReadHeader(Tex(HumanTexFile.FormatB8G8R8A8, 256, 64, sourceMips))!;
        var output = Tex(HumanTexFile.FormatBc7, 256, 64, outputMips);
        Assert.Null(HumanTexFile.OutputProblem(source, HumanTexFile.ReadHeader(output)!, output.LongLength));
    }

    [Theory]
    [InlineData("format")]
    [InlineData("size")]
    [InlineData("length")]
    [InlineData("layout")]
    public void AnInvalidOutputIsReported(string flaw)
    {
        var source = HumanTexFile.ReadHeader(Tex(HumanTexFile.FormatB8G8R8A8, 64, 64, 1))!;
        var output = flaw switch
        {
            "format" => Tex(HumanTexFile.FormatB8G8R8A8, 64, 64, 1),
            "size" => Tex(HumanTexFile.FormatBc7, 64, 32, 1),
            _ => Tex(HumanTexFile.FormatBc7, 64, 64, 2),
        };
        var length = flaw == "length" ? output.LongLength - 16 : output.LongLength;
        if (flaw == "layout")
            BinaryPrimitives.WriteUInt32LittleEndian(output.AsSpan(32), 0);
        Assert.NotNull(HumanTexFile.OutputProblem(source, HumanTexFile.ReadHeader(output)!, length));
    }

    [Fact]
    public void TheSizeBoundsAreTheCapsWithEveryMip()
    {
        // 4096 x 4096 x 4 bytes with all 13 mips (down to 1 x 1) is 89,478,484 bytes of levels; BC7 stores each 4x4 block (or smaller tail mip) in 16 bytes: 22,369,648.
        Assert.Equal(80 + 89_478_484L, HumanTexFile.MaximumSourceBytes);
        Assert.Equal(80 + 22_369_648L, HumanTexFile.MaximumOutputBytes);
    }

    // ---------- the lease lock: real files, real sharing ----------

    [Fact]
    public void CreateNewNeverOpensAnExistingLock()
    {
        Directory.CreateDirectory(convert);
        var path = HumanBc7Workspaces.LockPath(convert, Id(1));
        using (var first = FileStorageLocks.TryCreateNewShared(path))
            Assert.NotNull(first);
        Assert.Null(FileStorageLocks.TryCreateNewShared(path));
    }

    [Fact]
    public void CleanupNeverCreatesALock()
    {
        Directory.CreateDirectory(convert);
        var path = HumanBc7Workspaces.LockPath(convert, Id(2));
        Assert.Null(FileStorageLocks.TryOpenExistingExclusive(path));
        Assert.False(File.Exists(path));
    }

    [Fact]
    public void AnExclusiveOpenIsRefusedWhileTheSharedHoldIsOpenAndTheLockCannotBeDeleted()
    {
        if (!OperatingSystem.IsWindows())
            return;
        var (hold, id) = Leased(Id(3));
        var path = HumanBc7Workspaces.LockPath(convert, id);

        Assert.Null(FileStorageLocks.TryOpenExistingExclusive(path));
        Assert.ThrowsAny<IOException>(() => File.Delete(path));
        Assert.Equal(HumanBc7CleanupOutcome.Held, HumanBc7Workspaces.Cleanup(convert, id, CatalogueId));
        Assert.True(Directory.Exists(HumanBc7Workspaces.WorkspacePath(convert, id)));

        hold.Dispose();
        using (var exclusive = FileStorageLocks.TryOpenExistingExclusive(path))
            Assert.NotNull(exclusive);
    }

    [Fact]
    public void ASettledLeaseIsDeletedWorkspaceFirstThenItsLock()
    {
        var (hold, id) = Leased(Id(4));
        hold.Dispose();

        Assert.Equal(HumanBc7CleanupOutcome.Deleted, HumanBc7Workspaces.Cleanup(convert, id, CatalogueId));

        Assert.False(Directory.Exists(HumanBc7Workspaces.WorkspacePath(convert, id)));
        Assert.False(File.Exists(HumanBc7Workspaces.LockPath(convert, id)));
    }

    [Theory]
    [InlineData("catalogue")]
    [InlineData("unexpected-file")]
    [InlineData("subfolder")]
    [InlineData("owner-disagrees")]
    [InlineData("owner-unreadable")]
    [InlineData("record-unreadable")]
    [InlineData("empty-record-with-folder")]
    public void AnUnprovenOwnerIsKeptUntouched(string flaw)
    {
        var (hold, id) = Leased(Id(5));
        var workspace = HumanBc7Workspaces.WorkspacePath(convert, id);
        var lockPath = HumanBc7Workspaces.LockPath(convert, id);
        hold.Dispose();
        var catalogueId = CatalogueId;
        switch (flaw)
        {
            case "catalogue":
                catalogueId = new string('f', 32);
                break;
            case "unexpected-file":
                File.WriteAllBytes(Path.Combine(workspace, "notes.txt"), [1]);
                break;
            case "subfolder":
                Directory.CreateDirectory(Path.Combine(workspace, "in-0.tex.d"));
                break;
            case "owner-disagrees":
                HumanBc7Workspaces.WriteOwnerState(workspace, Owner(id, "Converting") with { ProcessId = 1 });
                break;
            case "owner-unreadable":
                File.WriteAllText(Path.Combine(workspace, HumanBc7Workspaces.OwnerFile), "{");
                break;
            case "record-unreadable":
                File.WriteAllText(lockPath, "not a record");
                break;
            case "empty-record-with-folder":
                File.WriteAllBytes(lockPath, []);
                break;
        }
        var before = Snapshot();

        Assert.Equal(HumanBc7CleanupOutcome.Unproven, HumanBc7Workspaces.Cleanup(convert, id, catalogueId));

        Assert.Equal(before, Snapshot());
    }

    [Theory]
    [InlineData("partial")]
    [InlineData("owner-gone")]
    [InlineData("empty")]
    [InlineData("folder-gone")]
    public void AnInterruptedCleanupIsProvenByItsLockAndFinished(string state)
    {
        var (hold, id) = Leased(Id(6));
        hold.Dispose();
        var workspace = HumanBc7Workspaces.WorkspacePath(convert, id);
        switch (state)
        {
            case "partial":
                File.Delete(HumanBc7Workspaces.InputPath(workspace, 0));
                break;
            case "owner-gone":
                foreach (var file in Directory.GetFiles(workspace))
                    File.Delete(file);
                File.WriteAllBytes(HumanBc7Workspaces.OutputPath(workspace, 0), [1, 2]);
                break;
            case "empty":
                foreach (var file in Directory.GetFiles(workspace))
                    File.Delete(file);
                break;
            case "folder-gone":
                Directory.Delete(workspace, recursive: true);
                break;
        }

        Assert.Equal(HumanBc7CleanupOutcome.Deleted, HumanBc7Workspaces.Cleanup(convert, id, CatalogueId));

        Assert.Empty(Directory.EnumerateFileSystemEntries(convert));
    }

    [Fact]
    public void ALockWithAnEmptyRecordAndNoFolderIsACrashRightAfterCreateNewAndIsRemoved()
    {
        Directory.CreateDirectory(convert);
        var id = Id(7);
        File.WriteAllBytes(HumanBc7Workspaces.LockPath(convert, id), []);

        Assert.Equal(HumanBc7CleanupOutcome.Deleted, HumanBc7Workspaces.Cleanup(convert, id, CatalogueId));
        Assert.Empty(Directory.EnumerateFileSystemEntries(convert));
    }

    [Fact]
    public void AFolderWithNoLockIsNeverDeleted()
    {
        Directory.CreateDirectory(convert);
        var id = Id(8);
        var workspace = HumanBc7Workspaces.WorkspacePath(convert, id);
        Directory.CreateDirectory(workspace);
        HumanBc7Workspaces.WriteOwnerState(workspace, Owner(id, "Ready"));

        Assert.Equal(HumanBc7CleanupOutcome.Unproven, HumanBc7Workspaces.Cleanup(convert, id, CatalogueId));
        var swept = HumanBc7Workspaces.Sweep(convert, CatalogueId, ThisProcess);

        Assert.Equal(1, swept.Unproven);
        Assert.True(File.Exists(Path.Combine(workspace, HumanBc7Workspaces.OwnerFile)));
        Assert.True(swept.KeptBytes > 0);
    }

    [Fact]
    public void TheSweepFinishesSettledLeasesKeepsHeldOnesAndNamesThisProcess()
    {
        if (!OperatingSystem.IsWindows())
            return;
        var (settledHold, settled) = Leased(Id(9));
        settledHold.Dispose();
        var (held, heldId) = Leased(Id(10));
        var (foreign, foreignId) = Leased(Id(11), new HumanCatalogueProcess(ThisProcess.Id + 1, ThisProcess.StartTicksUtc));

        var swept = HumanBc7Workspaces.Sweep(convert, CatalogueId, ThisProcess);

        Assert.Equal((1, 2, 0, 0), (swept.Deleted, swept.Held, swept.Unproven, swept.Failed));
        Assert.True(swept.HeldByThisProcess);
        Assert.False(File.Exists(HumanBc7Workspaces.LockPath(convert, settled)));
        Assert.True(Directory.Exists(HumanBc7Workspaces.WorkspacePath(convert, heldId)));
        Assert.True(Directory.Exists(HumanBc7Workspaces.WorkspacePath(convert, foreignId)));

        held.Dispose();
        var again = HumanBc7Workspaces.Sweep(convert, CatalogueId, ThisProcess);
        Assert.Equal((1, 1), (again.Deleted, again.Held));
        // Another process's live lease is never this process's: BC7 is not refused for it.
        Assert.False(again.HeldByThisProcess);
        foreign.Dispose();
    }

    // ---------- the lease ----------

    [Fact]
    public void TheConsumerReleasingLastSettlesTheLeaseOnce()
    {
        var settled = 0;
        var lease = NewLease(Id(12), _ => settled++);
        var native = lease.TryAddNative()!;
        native.Dispose();
        Assert.False(lease.IsSettled);
        Assert.True(Directory.Exists(lease.Workspace));

        lease.Consumer.Dispose();
        lease.Consumer.Dispose();
        native.Dispose();

        Assert.True(lease.IsSettled);
        Assert.Equal(1, settled);
        Assert.Equal(HumanBc7CleanupOutcome.Deleted, lease.Outcome);
        Assert.Empty(Directory.EnumerateFileSystemEntries(convert));
        Assert.Null(lease.TryAddNative());
    }

    [Fact]
    public void ANativeWriterReleasingLastSettlesTheLease()
    {
        if (!OperatingSystem.IsWindows())
            return;
        var lease = NewLease(Id(13));
        var native = lease.TryAddNative()!;
        lease.Consumer.Dispose();

        // The consumer is gone, but Penumbra may still write: a sweep must keep the workspace.
        Assert.Equal(HumanBc7CleanupOutcome.Held, HumanBc7Workspaces.Cleanup(convert, lease.Id, CatalogueId));
        Assert.True(File.Exists(HumanBc7Workspaces.InputPath(lease.Workspace, 0)));

        native.Dispose();

        Assert.True(lease.IsSettled);
        Assert.Empty(Directory.EnumerateFileSystemEntries(convert));
    }

    [Fact]
    public void ADetachWinsOverEveryLaterRelease()
    {
        if (!OperatingSystem.IsWindows())
            return;
        var detached = new List<FileStream>();
        var settled = 0;
        var lease = NewLease(Id(14), _ => settled++, stream =>
        {
            detached.Add(stream);
            return true;
        });
        var native = lease.TryAddNative()!;

        Assert.True(lease.Detach());
        Assert.Null(lease.TryAddNative());
        native.Dispose();
        lease.Consumer.Dispose();

        Assert.False(lease.IsSettled);
        Assert.Equal(0, settled);
        Assert.Single(detached);
        // The handle stays open: no cleanup can touch the workspace until the game exits.
        Assert.Equal(HumanBc7CleanupOutcome.Held, HumanBc7Workspaces.Cleanup(convert, lease.Id, CatalogueId));
        Assert.True(HumanBc7Workspaces.Sweep(convert, CatalogueId, ThisProcess).HeldByThisProcess);
        kept.AddRange(detached);
    }

    // ---------- the save's conversion (fake converter) ----------

    [Fact]
    public async Task WithNothingEligibleThePlanIsUnchangedAndTheConverterIsNeverAsked()
    {
        var plan = await Plan(Local(Write("top.mdl", Bytes(64)), Model), Local(Write("norm.tex", Tex(HumanTexFile.FormatB8G8R8A8, 16, 16, 1)), Normal),
            Local(Write("bc5.tex", Tex(0x6230, 16, 16, 1)), Base));
        var converter = new FakeConverter { Refusal = "must not be asked" };

        var result = await HumanBc7Conversion.ConvertAsync(plan, Context(converter), CancellationToken.None);

        Assert.Same(plan, result.Plan);
        Assert.Null(result.Lease);
        Assert.Equal((0, 3), (result.Converted, result.Kept));
        Assert.Equal(0, converter.Asked + converter.Started);
        Assert.False(Directory.Exists(convert));
    }

    [Fact]
    public async Task AnUnavailableConverterRefusesTheSaveWhenATextureIsEligible()
    {
        var plan = await Plan(Local(Write("base.tex", Tex(HumanTexFile.FormatB8G8R8A8, 64, 64, 1)), Base));

        var result = await HumanBc7Conversion.ConvertAsync(plan, Context(new FakeConverter { Refusal = "Penumbra is not loaded" }), CancellationToken.None);

        Assert.Equal("Penumbra is not loaded", result.Refusal);
        Assert.Null(result.Plan);
        Assert.False(Directory.Exists(convert));
        Assert.True(HumanBc7Gate.TryReserve());
    }

    [Fact]
    public async Task AConvertedTextureIsProtectedFromNativeCompletionUntilTheConsumerReleases()
    {
        if (!OperatingSystem.IsWindows())
            return;
        var source = Write("base.tex", Tex(HumanTexFile.FormatB8G8R8A8, 64, 64, 1));
        var original = File.ReadAllBytes(source);
        var plan = await Plan(Local(source, Base), Local(Write("top.mdl", Bytes(64)), Model));
        var sweeps = new List<HumanBc7SweepResult>();
        var converter = new FakeConverter();
        // As Penumbra's task completes (the output written, both holders still held): a sweep must not touch the output.
        converter.Completed += () => sweeps.Add(HumanBc7Workspaces.Sweep(convert, CatalogueId, Other));
        // After the native hold ended and the output was validated and hashed (the report after each file), before
        // the next file or the re-hash: the consumer alone holds the lease, and the same holds.
        var progress = new Inline(report =>
        {
            if (report.Completed == report.Total)
                sweeps.Add(HumanBc7Workspaces.Sweep(convert, CatalogueId, Other));
        });

        var result = await HumanBc7Conversion.ConvertAsync(plan, Context(converter, progress), CancellationToken.None);

        Assert.Null(result.Refusal);
        Assert.Equal((1, 1), (result.Converted, result.Kept));
        var lease = result.Lease!;
        // Before import: the consumer still holds the lease.
        sweeps.Add(HumanBc7Workspaces.Sweep(convert, CatalogueId, Other));
        Assert.Equal(3, sweeps.Count);
        Assert.All(sweeps, swept => Assert.Equal((0, 1), (swept.Deleted, swept.Held)));
        var output = result.Plan!.Files.Single(file => file.Source.StartsWith(lease.Workspace, StringComparison.Ordinal));
        Assert.True(File.Exists(output.Source));
        Assert.Equal(HumanTexFile.FormatBc7, HumanTexFile.ReadHeader(File.ReadAllBytes(output.Source))!.Format);
        Assert.Equal(output.Blob.Hash.Value, result.Plan.Paths.Single(path => path.GamePath == Base).Blob);
        Assert.Equal(result.Plan.Files.Sum(file => file.Blob.Size), result.Plan.Counts.Bytes);
        Assert.Equal(original, File.ReadAllBytes(source));
        Assert.Equal(1, converter.Started);
        Assert.False(HumanBc7Gate.TryReserve());

        lease.Consumer.Dispose();

        Assert.True(lease.IsSettled);
        Assert.Empty(Directory.EnumerateFileSystemEntries(convert));
        Assert.True(HumanBc7Gate.TryReserve());
    }

    [Theory]
    [InlineData("throw")]
    [InlineData("fault")]
    [InlineData("null-task")]
    [InlineData("invalid-output")]
    [InlineData("no-output")]
    [InlineData("source-changed")]
    public async Task AFailedConversionRefusesTheSaveAndCleansUp(string failure)
    {
        var source = Write("base.tex", Tex(HumanTexFile.FormatB8G8R8A8, 64, 64, 1));
        var plan = await Plan(Local(source, Base));
        var converter = new FakeConverter
        {
            Throw = failure == "throw",
            Fault = failure == "fault",
            NullTask = failure == "null-task",
            Output = failure switch
            {
                "invalid-output" => Tex(HumanTexFile.FormatB8G8R8A8, 64, 64, 1),
                "no-output" => [],
                _ => null,
            },
            AfterConvert = failure == "source-changed" ? () => File.WriteAllBytes(source, Tex(HumanTexFile.FormatB8G8R8X8, 64, 64, 1)) : null,
        };

        var result = await HumanBc7Conversion.ConvertAsync(plan, Context(converter), CancellationToken.None);

        Assert.NotNull(result.Refusal);
        Assert.Null(result.Plan);
        Assert.Null(result.Lease);
        // A refusal is never a disguised skip, and nothing of the save's workspace stays behind.
        Assert.Empty(Directory.EnumerateFileSystemEntries(convert));
        Assert.True(HumanBc7Gate.TryReserve());
    }

    [Fact]
    public async Task ACancelledSaveKeepsTheWorkspaceUntilPenumbrasTaskEndsAndImportsNothing()
    {
        if (!OperatingSystem.IsWindows())
            return;
        var plan = await Plan(Local(Write("base.tex", Tex(HumanTexFile.FormatB8G8R8A8, 64, 64, 1)), Base),
            Local(Write("ear.tex", Tex(HumanTexFile.FormatB8G8R8A8, 32, 32, 1)), Diffuse));
        var pending = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var converter = new FakeConverter { Pending = pending };
        using var cancel = new CancellationTokenSource();
        converter.OnStart = () => cancel.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => HumanBc7Conversion.ConvertAsync(plan, Context(converter), cancel.Token));

        // The consumer is gone; Penumbra's task still runs: kept, and the next file was never started.
        Assert.Equal(1, converter.Started);
        var swept = HumanBc7Workspaces.Sweep(convert, CatalogueId, Other);
        Assert.Equal((0, 1), (swept.Deleted, swept.Held));
        Assert.False(HumanBc7Gate.TryReserve());

        pending.SetResult();
        await converter.LastTask!;
        await WaitUntil(() => !Directory.EnumerateFileSystemEntries(convert).Any());

        // The late result was deleted with the workspace, never validated or imported, and the settled lease frees the gate
        // (its settlement runs on the task's continuation, so it is waited for).
        await WaitUntil(HumanBc7Gate.TryReserve);
    }

    [Fact]
    public async Task ASecondBc7SaveIsRefusedWhileTheFirstLeaseIsHeld()
    {
        var plan = await Plan(Local(Write("base.tex", Tex(HumanTexFile.FormatB8G8R8A8, 64, 64, 1)), Base));
        var first = await HumanBc7Conversion.ConvertAsync(plan, Context(new FakeConverter()), CancellationToken.None);

        var second = await HumanBc7Conversion.ConvertAsync(plan, Context(new FakeConverter()), CancellationToken.None);

        Assert.Equal(HumanBc7Conversion.BusyRefusal, second.Refusal);
        first.Lease!.Consumer.Dispose();
        var third = await HumanBc7Conversion.ConvertAsync(plan, Context(new FakeConverter()), CancellationToken.None);
        Assert.Null(third.Refusal);
        third.Lease!.Consumer.Dispose();
    }

    [Fact]
    public async Task ALeaseThisProcessKeptFromAnEarlierLoadRefusesBc7()
    {
        if (!OperatingSystem.IsWindows())
            return;
        var (hold, _) = Leased(Id(15));
        var plan = await Plan(Local(Write("base.tex", Tex(HumanTexFile.FormatB8G8R8A8, 64, 64, 1)), Base));

        var result = await HumanBc7Conversion.ConvertAsync(plan, Context(new FakeConverter()), CancellationToken.None);

        Assert.Equal(HumanBc7Conversion.ReloadRefusal, result.Refusal);
        hold.Dispose();
    }

    [Fact]
    public async Task TheBudgetIsCheckedBeforeTheNextCopyKeptWorkspacesIncluded()
    {
        var plan = await Plan(Local(Write("base.tex", Tex(HumanTexFile.FormatB8G8R8A8, 64, 64, 1)), Base));
        // A budget that fits one file's copy and output with 64 KiB to spare: enough with nothing kept...
        var budget = plan.Files.Single().Blob.Size + HumanTexFile.MaximumOutputBytes + 64 * 1024;
        var fits = await HumanBc7Conversion.ConvertAsync(plan, Context(new FakeConverter()) with { BudgetBytes = budget }, CancellationToken.None);
        Assert.Null(fits.Refusal);
        fits.Lease!.Consumer.Dispose();
        // ...but not with a kept (unproven, never deleted) workspace of 1 MiB beside it.
        var keptWorkspace = HumanBc7Workspaces.WorkspacePath(convert, Id(16));
        Directory.CreateDirectory(keptWorkspace);
        File.WriteAllBytes(Path.Combine(keptWorkspace, "in-0.tex"), new byte[1024 * 1024]);
        var full = await HumanBc7Conversion.ConvertAsync(plan, Context(new FakeConverter()) with { BudgetBytes = budget }, CancellationToken.None);
        Assert.Equal("the conversion workspace is full; restart the game to release it", full.Refusal);
        Directory.Delete(keptWorkspace, recursive: true);

        var result = await HumanBc7Conversion.ConvertAsync(plan, Context(new FakeConverter()) with { BudgetBytes = HumanTexFile.MaximumOutputBytes },
            CancellationToken.None);
        var noSpace = await HumanBc7Conversion.ConvertAsync(plan, Context(new FakeConverter()) with { FreeBytes = _ => 1 }, CancellationToken.None);

        Assert.Equal("the conversion workspace is full; restart the game to release it", result.Refusal);
        Assert.Equal("there is not enough free disk space for the conversion", noSpace.Refusal);
        Assert.Empty(Directory.EnumerateFileSystemEntries(convert));
    }

    [Fact]
    public async Task AnUnloadBeforeTheLeaseIsAttachedDetachesItAtOnceAndRefusesBc7OnAnyRoot()
    {
        // Review finding: a save reserved the gate, then unload ran before its lease existed. The lease attached later
        // is detached at once: never settled, closed or used after unload.
        var settled = 0;
        Assert.True(HumanBc7Gate.TryReserve());
        Assert.True(HumanBc7Gate.DetachAtUnload());
        var lease = NewLease(Id(17), _ => settled++, Keep);

        HumanBc7Gate.Attach(lease);

        Assert.True(lease.IsDetached);
        Assert.Null(lease.TryAddNative());
        lease.Consumer.Dispose();
        Assert.False(lease.IsSettled);
        Assert.Equal(0, settled);
        Assert.False(HumanBc7Gate.TryReserve());
        // A later load (a fresh gate) on another root: the process-wide record still refuses BC7 before any sweep.
        Assert.True(HumanBc7Gate.DetachedInThisProcess);
        var otherRoot = Path.Combine(root, "other-catalogue");
        Directory.CreateDirectory(otherRoot);
        var plan = await Plan(Local(Write("base.tex", Tex(HumanTexFile.FormatB8G8R8A8, 64, 64, 1)), Base));
        var converter = new FakeConverter();
        var result = await HumanBc7Conversion.ConvertAsync(plan, Context(converter) with { CatalogueRoot = otherRoot }, CancellationToken.None);
        Assert.Equal(HumanBc7Conversion.ReloadRefusal, result.Refusal);
        Assert.Equal(0, converter.Started);
        Assert.False(Directory.Exists(HumanBc7Workspaces.Folder(otherRoot)));
    }

    [Fact]
    public async Task ASaveWithoutBc7ProceedsWhileADetachedLeaseIsKept()
    {
        var lease = NewLease(Id(18), detacher: Keep);
        HumanBc7Gate.Attach(lease);
        Assert.True(HumanBc7Gate.DetachAtUnload());
        Assert.True(HumanBc7Gate.DetachedInThisProcess);
        var read = Read(Local(Write("base.tex", Tex(HumanTexFile.FormatB8G8R8A8, 64, 64, 1)), Base));

        var result = await HumanCatalogueCapture.CaptureAsync("Plain", new HumanCatalogueStore(catalogue),
            _ => Task.FromResult(new HumanCatalogueReadResult(read, null)), () => Now, CancellationToken.None);

        Assert.Null(result.Refusal);
        Assert.DoesNotContain(result.Lines, line => line.StartsWith("BC7", StringComparison.Ordinal));
        Assert.True(Directory.Exists(lease.Workspace));
    }

    [Fact]
    public void ALockHeldAtThePublicationBoundaryIsKept()
    {
        if (!OperatingSystem.IsWindows())
            return;
        // Right after create-new: the lock is held with no record and no folder yet.
        Directory.CreateDirectory(convert);
        var id = Id(19);
        var hold = FileStorageLocks.TryCreateNewShared(HumanBc7Workspaces.LockPath(convert, id))!;
        Assert.Equal(HumanBc7CleanupOutcome.Held, HumanBc7Workspaces.Cleanup(convert, id, CatalogueId));
        // The record written and the folder made, before owner.json is published: still held, still kept.
        Assert.True(HumanBc7Workspaces.WriteOwnership(hold,
            new HumanBc7Ownership(HumanBc7Ownership.CurrentFormat, id, CatalogueId, ThisProcess.Id, ThisProcess.StartTicksUtc)));
        Directory.CreateDirectory(HumanBc7Workspaces.WorkspacePath(convert, id));
        var swept = HumanBc7Workspaces.Sweep(convert, CatalogueId, Other);
        Assert.Equal((0, 1, 0), (swept.Deleted, swept.Held, swept.Unproven));
        Assert.True(Directory.Exists(HumanBc7Workspaces.WorkspacePath(convert, id)));
        hold.Dispose();
    }

    // ---------- the whole save ----------

    [Fact]
    public async Task ASaveWithBc7ReportsWhatItsSweepKept()
    {
        // A folder with no lock is never proven RSC's own: kept, and reported in the save's lines (no path shown).
        Directory.CreateDirectory(convert);
        var unproven = HumanBc7Workspaces.WorkspacePath(convert, Id(20));
        Directory.CreateDirectory(unproven);
        File.WriteAllBytes(Path.Combine(unproven, "in-0.tex"), [1, 2, 3]);
        var read = Read(Local(Write("base.tex", Tex(HumanTexFile.FormatB8G8R8A8, 64, 64, 1)), Base));

        var result = await HumanCatalogueCapture.CaptureAsync("Rsc One", new HumanCatalogueStore(catalogue),
            _ => Task.FromResult(new HumanCatalogueReadResult(read, null)), () => Now, CancellationToken.None, bc7: Context(new FakeConverter()));

        Assert.Null(result.Refusal);
        var line = Assert.Single(result.Lines, text => text.StartsWith("BC7 workspace:", StringComparison.Ordinal));
        Assert.Contains("1 not proven RSC's own", line, StringComparison.Ordinal);
        Assert.DoesNotContain(root, line, StringComparison.Ordinal);
        Assert.True(File.Exists(Path.Combine(unproven, "in-0.tex")));
    }

    [Fact]
    public async Task ASaveWithBc7StoresTheConvertedTextureKeepsTheOriginalAndCleansUp()
    {
        if (!OperatingSystem.IsWindows())
            return;
        var source = Write("base.tex", Tex(HumanTexFile.FormatB8G8R8A8, 64, 64, 1));
        var original = File.ReadAllBytes(source);
        var read = Read(Local(source, Base), Local(Write("top.mdl", Bytes(64)), Model));
        var store = new HumanCatalogueStore(catalogue);
        var reads = 0;
        HumanBc7SweepResult? duringSecondRead = null;
        Task<HumanCatalogueReadResult> Reading(CancellationToken _)
        {
            // The second read runs after every import and before the entry write: the consumer still holds the lease.
            if (++reads == 2)
                duringSecondRead = HumanBc7Workspaces.Sweep(convert, CatalogueId, Other);
            return Task.FromResult(new HumanCatalogueReadResult(read, null));
        }

        var result = await HumanCatalogueCapture.CaptureAsync("Rsc One", store, Reading, () => Now, CancellationToken.None,
            bc7: Context(new FakeConverter()));

        Assert.Null(result.Refusal);
        Assert.Equal((0, 1), (duringSecondRead!.Deleted, duringSecondRead.Held));
        var entry = result.Entry!;
        var stored = entry.Paths.Single(path => path.GamePath == Base).Blob!;
        Assert.NotEqual(Hash(original), stored);
        Assert.True(File.Exists(Path.Combine(catalogue, "blobs", stored + ".blob")));
        Assert.Contains(result.Lines, line => line.StartsWith("BC7: 1 texture(s) converted, 1 file(s) kept as they are", StringComparison.Ordinal));
        Assert.Equal(original, File.ReadAllBytes(source));
        Assert.Empty(Directory.EnumerateFileSystemEntries(convert));
    }

    [Fact]
    public async Task ASaveWithBc7AndNothingEligibleStoresWhatASaveWithoutItStores()
    {
        var read = Read(Local(Write("top.mdl", Bytes(64)), Model), Local(Write("norm.tex", Tex(HumanTexFile.FormatB8G8R8A8, 16, 16, 1)), Normal));
        var converter = new FakeConverter();

        var with = await HumanCatalogueCapture.CaptureAsync("With", new HumanCatalogueStore(catalogue), _ => Task.FromResult(new HumanCatalogueReadResult(read, null)),
            () => Now, CancellationToken.None, bc7: Context(converter));
        var without = await HumanCatalogueCapture.CaptureAsync("Without", new HumanCatalogueStore(catalogue),
            _ => Task.FromResult(new HumanCatalogueReadResult(read, null)), () => Now, CancellationToken.None);

        Assert.Equal(0, converter.Asked + converter.Started);
        Assert.Equal(without.Entry!.Paths, with.Entry!.Paths);
        Assert.Equal(without.Entry.Blobs, with.Entry.Blobs);
        Assert.Equal(without.Entry.Counts, with.Entry.Counts);
        Assert.Contains(with.Lines, line => line.StartsWith("BC7: 0 texture(s) converted", StringComparison.Ordinal));
    }

    [Fact]
    public async Task ARefusedConversionWritesNoEntry()
    {
        var read = Read(Local(Write("base.tex", Tex(HumanTexFile.FormatB8G8R8A8, 64, 64, 1)), Base));
        var store = new HumanCatalogueStore(catalogue);

        var result = await HumanCatalogueCapture.CaptureAsync("Rsc One", store, _ => Task.FromResult(new HumanCatalogueReadResult(read, null)),
            () => Now, CancellationToken.None, bc7: Context(new FakeConverter { Fault = true }));

        Assert.StartsWith("BC7 conversion: Penumbra could not convert a texture", result.Refusal, StringComparison.Ordinal);
        Assert.Null(result.Entry);
        Assert.False(store.HasLabel("Rsc One"));
    }

    [Theory]
    [InlineData("capture Rsc One bc7+ current-customize+", true, "Rsc One", true)]
    [InlineData("capture Rsc One current-customize+", true, "Rsc One", false)]
    [InlineData("capture Rsc One bc7+", true, "Rsc One", true)]
    public void TheSaveStepCarriesTheBc7Option(string step, bool parsed, string label, bool bc7)
    {
        Assert.Equal(parsed, HumanCatalogueCaptureCommand.TryParse(step, out var foundLabel, out HumanCatalogueProfileMode _, out var foundBc7));
        Assert.Equal((label, bc7), (foundLabel, foundBc7));
        // The older parse never takes a BC7 step as a plain capture.
        Assert.Equal(!bc7, HumanCatalogueCaptureCommand.TryParse(step, out _, out HumanCatalogueProfileMode _));
    }

    // ---------- helpers ----------

    private static readonly HumanCatalogueProcess Other = new(ThisProcess.Id + 7, 1);

    private static string Id(int n) => n.ToString("x32");

    /// <summary>A detacher that keeps the handle open until the test ends (as the game's exit would).</summary>
    private bool Keep(FileStream stream)
    {
        kept.Add(stream);
        return true;
    }

    private HumanBc7Context Context(IHumanTextureConverter converter, IProgress<HumanBc7Progress>? progress = null) =>
        new(converter, null, catalogue, CatalogueId, ThisProcess, _ => true, progress);

    /// <summary>A lease lock created and held shared, with its record, and a published workspace holding one input.</summary>
    private (StorageLockHold Hold, string Id) Leased(string id, HumanCatalogueProcess? process = null)
    {
        Directory.CreateDirectory(convert);
        var owner = process ?? ThisProcess;
        var hold = FileStorageLocks.TryCreateNewShared(HumanBc7Workspaces.LockPath(convert, id))!;
        Assert.True(HumanBc7Workspaces.WriteOwnership(hold,
            new HumanBc7Ownership(HumanBc7Ownership.CurrentFormat, id, CatalogueId, owner.Id, owner.StartTicksUtc)));
        var workspace = HumanBc7Workspaces.WorkspacePath(convert, id);
        Directory.CreateDirectory(workspace);
        File.WriteAllBytes(HumanBc7Workspaces.InputPath(workspace, 0), [1, 2, 3]);
        HumanBc7Workspaces.WriteOwnerState(workspace, Owner(id, "Converting", owner));
        return (hold, id);
    }

    private HumanBc7Lease NewLease(string id, Action<HumanBc7Lease>? settled = null, Func<FileStream, bool>? detacher = null)
    {
        var (hold, _) = Leased(id);
        return new HumanBc7Lease(hold, null, convert,
            new HumanBc7Ownership(HumanBc7Ownership.CurrentFormat, id, CatalogueId, ThisProcess.Id, ThisProcess.StartTicksUtc),
            detacher ?? (_ => true), settled ?? (_ => { }));
    }

    private static HumanBc7OwnerState Owner(string id, string state, HumanCatalogueProcess? process = null)
    {
        var owner = process ?? ThisProcess;
        return new HumanBc7OwnerState(HumanBc7OwnerState.CurrentFormat, id, CatalogueId, owner.Id, owner.StartTicksUtc, state);
    }

    private string Snapshot() =>
        string.Join("|", Directory.EnumerateFileSystemEntries(convert, "*", SearchOption.AllDirectories).Order(StringComparer.Ordinal)
            .Select(path => File.Exists(path) ? $"{path}:{Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(path)))}" : path));

    private async Task<HumanCataloguePlan> Plan(params AppearanceResourceEntry[] entries)
    {
        var (plan, refusal) = await HumanCataloguePlanner.PlanAsync(Read(entries), CancellationToken.None);
        Assert.Null(refusal);
        return plan!;
    }

    private HumanCatalogueRead Read(params AppearanceResourceEntry[] entries) =>
        new(mods, entries, Convert.ToBase64String(Encoding.UTF8.GetBytes("synthetic glamourer state")),
            CustomizeReferences.For(CustomizeReferences.TestPlayer()), "synthetic-manipulations", new AppearanceCharacterRace(1, 1, 0), 1, [],
            Versions, "0:1:2");

    private static AppearanceResourceEntry Local(string file, params string[] gamePaths) => new(file, gamePaths);

    private string Write(string name, byte[] bytes)
    {
        var path = Path.Combine(mods, name);
        File.WriteAllBytes(path, bytes);
        return path;
    }

    private static byte[] Bytes(int length) => Enumerable.Range(0, length).Select(index => (byte)(index * 7 + 3)).ToArray();

    private static string Hash(byte[] bytes) => Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();

    /// <summary>A structurally valid texture: an 80-byte 2D header, mips laid out one after another, a recognizable payload.</summary>
    internal static byte[] Tex(uint format, int width, int height, int mips)
    {
        var offsets = new List<uint>();
        long size = 80;
        for (var level = 0; level < mips; level++)
        {
            offsets.Add((uint)size);
            size += HumanTexFile.LevelBytes(format == 0x6230 || format == 0x3420 ? HumanTexFile.FormatBc7 : format,
                Math.Max(1, width >> level), Math.Max(1, height >> level)) ?? 16;
        }
        var bytes = new byte[size];
        Header(HumanTexFile.TextureType2D, format, width, height, 1, mips, 0, [0, (uint)Math.Min(1, mips - 1), (uint)Math.Min(2, mips - 1)],
            offsets.ToArray()).CopyTo(bytes, 0);
        for (var index = 80; index < bytes.Length; index++)
            bytes[index] = (byte)(index * 31 + format);
        return bytes;
    }

    private static byte[] Header(uint attributes, uint format, int width, int height, int depth, int mips, int arraySize, uint[] lods, uint[] surfaces)
    {
        var bytes = new byte[80];
        BinaryPrimitives.WriteUInt32LittleEndian(bytes, attributes);
        BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(4), format);
        BinaryPrimitives.WriteUInt16LittleEndian(bytes.AsSpan(8), (ushort)width);
        BinaryPrimitives.WriteUInt16LittleEndian(bytes.AsSpan(10), (ushort)height);
        BinaryPrimitives.WriteUInt16LittleEndian(bytes.AsSpan(12), (ushort)depth);
        bytes[14] = (byte)mips;
        bytes[15] = (byte)arraySize;
        for (var i = 0; i < 3; i++)
            BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(16 + 4 * i), lods[i]);
        for (var i = 0; i < surfaces.Length; i++)
            BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(28 + 4 * i), surfaces[i]);
        return bytes;
    }

    /// <summary>Waits up to about five seconds; <paramref name="condition"/> is evaluated until it first holds, never after.</summary>
    private static async Task WaitUntil(Func<bool> condition)
    {
        for (var attempt = 0; attempt < 500; attempt++)
        {
            if (condition())
                return;
            await Task.Delay(10);
        }
        Assert.Fail("the condition did not hold in time");
    }

    /// <summary>Reports synchronously, on the converting thread.</summary>
    private sealed class Inline(Action<HumanBc7Progress> report) : IProgress<HumanBc7Progress>
    {
        public void Report(HumanBc7Progress value) => report(value);
    }

    /// <summary>
    /// The fake converter: writes a valid BC7 texture of the input's size (or
    /// <see cref="Output"/>) to the separate output path. It can refuse,
    /// throw, fault, return no task, stay pending, or change a file after converting.
    /// </summary>
    private sealed class FakeConverter : IHumanTextureConverter
    {
        public string? Refusal { get; init; }
        public bool Throw { get; init; }
        public bool Fault { get; init; }
        public bool NullTask { get; init; }
        public byte[]? Output { get; init; }
        public Action? AfterConvert { get; init; }
        public TaskCompletionSource? Pending { get; init; }
        public Action? OnStart { get; set; }
        public int Asked { get; private set; }
        public int Started { get; private set; }
        public Task? LastTask { get; private set; }

        /// <summary>Runs when a conversion's task completes, before the save's own continuation resumes it.</summary>
        public event Action? Completed;

        public string? Unavailable()
        {
            Asked++;
            return Refusal;
        }

        public Task Start(string inputFile, string outputFile)
        {
            Started++;
            Assert.NotEqual(inputFile, outputFile);
            OnStart?.Invoke();
            if (Throw)
                throw new InvalidOperationException("a path C:/x");
            if (NullTask)
                return null!;
            if (Fault)
                return LastTask = Task.FromException(new IOException("a path C:/x"));
            var input = HumanTexFile.ReadHeader(File.ReadAllBytes(inputFile))!;
            Task task = Pending is { } pending ? pending.Task : Task.CompletedTask;
            LastTask = task.ContinueWith(_ =>
            {
                if (Output is not { Length: 0 })
                    File.WriteAllBytes(outputFile, Output ?? Tex(HumanTexFile.FormatBc7, input.Width, input.Height, input.MipCount));
                AfterConvert?.Invoke();
                Completed?.Invoke();
            }, CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
            return LastTask;
        }
    }
}
