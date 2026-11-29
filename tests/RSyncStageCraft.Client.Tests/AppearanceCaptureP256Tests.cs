using RSyncStageCraft.Core.Appearance;
using RSyncStageCraft.Core.Protocol;

namespace RSyncStageCraft.Tests;

/// <summary>
/// P256 at capture: a file over 256 MiB is excluded by its length with the new
/// text, and a Glamourer state over 64 MiB is still refused with its unchanged
/// text. The live reader already refuses state text over 2 MiB
/// (GameAppearanceCaptureReader.MaximumGlamourerTextLength), so
/// only a read built here reaches the 64 MiB check.
/// </summary>
public sealed class AppearanceCaptureP256Tests : IDisposable
{
    private static readonly RscUserId Owner = new("alice");
    private readonly string root = Path.Combine(Path.GetTempPath(), "rsc-appearance-capture-p256", Guid.NewGuid().ToString("N"));

    public AppearanceCaptureP256Tests() => Directory.CreateDirectory(root);

    public void Dispose()
    {
        try
        {
            Directory.Delete(root, recursive: true);
        }
        catch (IOException)
        {
        }
    }

    [Fact]
    public async Task AFileOverTheLimitIsExcludedByItsLengthWithTheNewText()
    {
        // Sized, never written: the length check comes before any read.
        var big = Path.Combine(root, "big.tex");
        await using (var file = File.Create(big))
            file.SetLength(AppearanceLimits.MaximumBlobBytes + 1);
        var small = Path.Combine(root, "small.tex");
        await File.WriteAllBytesAsync(small, [1, 2, 3]);

        using var plan = await AppearanceCapturePlanner.PlanAsync(Owner,
            new AppearanceCaptureRead(AppearanceCaptureSource.CurrentCharacter, "glamourer-state",
            [
                new(big, ["chara/x/big.tex"]),
                new(small, ["chara/x/small.tex"]),
            ], PenumbraModDirectory: root),
            Path.Combine(root, "work"));

        Assert.True(plan.CanUpload);
        Assert.Equal(1, plan.FileCount);
        var excluded = Assert.Single(plan.Excluded);
        Assert.Equal(("chara/x/big.tex", AppearanceCaptureExclusion.TooLarge), (excluded.GamePath, excluded.Reason));
        Assert.Equal("file is larger than 256 MiB", AppearanceCaptureText.Exclusion(AppearanceCaptureExclusion.TooLarge));
    }

    [Fact]
    public void AMaximumSizeUploadReservationFitsTheSmallestCache()
    {
        // 56 + 2 x raw + raw / 1024 + 64 KiB for the envelope and the Brotli scratch.
        Assert.Equal(537_198_648L, AppearanceBlobCache.UploadTemporaryBytes(AppearanceLimits.MaximumBlobBytes));
        Assert.True(AppearanceBlobCache.UploadTemporaryBytes(AppearanceLimits.MaximumBlobBytes) < AppearanceBlobCache.MinimumLimitBytes);
    }

    [Fact]
    public async Task AGlamourerStateOver64MiBIsStillRefused()
    {
        var state = new string('A', checked((int)AppearanceLimits.MaximumLegacyMemberBytes + 4));
        using var plan = await AppearanceCapturePlanner.PlanAsync(Owner,
            new AppearanceCaptureRead(AppearanceCaptureSource.CurrentCharacter, state, []), Path.Combine(root, "work"));

        Assert.False(plan.CanUpload);
        Assert.Null(plan.Manifest);
        Assert.Equal(AppearanceCaptureRefusal.GlamourerStateTooLarge, plan.Refusal);
        Assert.Equal("The Glamourer state is larger than 64 MiB.", AppearanceCaptureText.Refusal(AppearanceCaptureRefusal.GlamourerStateTooLarge));
        Assert.True(!Directory.Exists(Path.Combine(root, "work")) || Directory.GetFiles(Path.Combine(root, "work")).Length == 0);
    }
}
