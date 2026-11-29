#nullable enable
using System.Buffers.Binary;
using System.Text;
using RSyncStageCraft.Core.Appearance;
using RSyncStageCraft.Core.Protocol;

namespace RSyncStageCraft.Tests;

/// <summary>
/// P256: the per-file limit is 256 MiB, exactly 268,435,456 bytes, while the
/// non-file members keep their own bounds: 64 MiB in formats 1 and 2 (checked
/// in manifest validation, so on every create and every parse) and the format-3
/// bounds. Every hash and path here is synthetic.
/// </summary>
public sealed class AppearanceP256LimitTests
{
    private const long Mib = 1024L * 1024;
    private static readonly RscUserId Owner = new("alice");
    private const string Top = "chara/equipment/e0001/model/c0101e0001_top.mdl";
    private const string BaseSklb = "chara/human/c1801/skeleton/base/b0001/skl_c1801b0001.sklb";
    private const string Deformer = SkeletonResourcePaths.DeformerGamePath;
    private const ushort Viera = 1801;

    private static AppearanceBlobRef Blob(string content, long size) =>
        new(ContentHash.Of(Encoding.UTF8.GetBytes(content)), size);

    private static AppearanceFileEntry[] GroupFiles() =>
        [new(Top, Blob("top", 2048)), new(BaseSklb, Blob("base", 48)), new(Deformer, Blob("pbd", 88))];

    [Fact]
    public void TheLimitsHaveTheirP256Values()
    {
        Assert.Equal(268_435_456L, AppearanceLimits.MaximumBlobBytes);
        Assert.Equal(256 * Mib, AppearanceLimits.MaximumBlobBytes);
        Assert.Equal(268_435_512L, AppearanceBlobEnvelopeHeader.MaximumEnvelopeBytes);
        Assert.Equal(67_108_864L, AppearanceLimits.MaximumLegacyMemberBytes);
        // Unchanged by P256.
        Assert.Equal(1_073_741_824L, AppearanceLimits.MaximumBundleBytes);
        Assert.Equal(4096, AppearanceLimits.MaximumFiles);
        Assert.Equal(2 * 1024 * 1024, AppearanceLimits.MaximumManifestBytes);
        Assert.Equal(1 * Mib, AppearanceLimits.MaximumHumanGlamourerBytes);
        Assert.Equal(8 * Mib, AppearanceLimits.MaximumHumanPenumbraMetaBytes);
        Assert.Equal(256L * 1024, AppearanceLimits.MaximumHumanCustomizePlusBytes);
        Assert.Equal(256L * 1024, AppearanceLimits.MaximumHumanFactsBytes);
        Assert.Equal(8 * Mib, AppearanceLimits.MaximumHumanGlamourerReferenceBytes);
    }

    [Fact]
    public void ABlobOfExactlyTheLimitIsValidAndOneByteMoreIsNot()
    {
        Assert.True(Blob("x", AppearanceLimits.MaximumBlobBytes).IsValid);
        Assert.False(Blob("x", AppearanceLimits.MaximumBlobBytes + 1).IsValid);
        Assert.True(new AppearanceFileEntry(Top, Blob("x", AppearanceLimits.MaximumBlobBytes)).IsValid);
        Assert.False(new AppearanceFileEntry(Top, Blob("x", AppearanceLimits.MaximumBlobBytes + 1)).IsValid);
    }

    [Theory]
    [InlineData(AppearanceBlobCodec.Raw)]
    [InlineData(AppearanceBlobCodec.Brotli)]
    public void AnEnvelopeHeaderAcceptsExactlyTheLimit(AppearanceBlobCodec codec)
    {
        var hash = ContentHash.Of("x"u8.ToArray());
        var atLimit = new AppearanceBlobEnvelopeHeader(codec, AppearanceLimits.MaximumBlobBytes, AppearanceLimits.MaximumBlobBytes, hash);
        Assert.True(atLimit.IsValid);
        Assert.Equal(AppearanceEnvelopeStatus.Valid, AppearanceBlobEnvelopeHeader.TryRead(atLimit.ToBytes(), out var read));
        Assert.Equal(AppearanceLimits.MaximumBlobBytes, read!.UncompressedSize);

        // One byte more, written by hand (ToBytes refuses an invalid header).
        var over = atLimit.ToBytes();
        BinaryPrimitives.WriteInt64LittleEndian(over.AsSpan(8), AppearanceLimits.MaximumBlobBytes + 1);
        BinaryPrimitives.WriteInt64LittleEndian(over.AsSpan(16), AppearanceLimits.MaximumBlobBytes + 1);
        Assert.Equal(AppearanceEnvelopeStatus.SizeOutOfRange, AppearanceBlobEnvelopeHeader.TryRead(over, out _));

        if (codec == AppearanceBlobCodec.Brotli)
        {
            // A Brotli stored size above the raw size stays invalid.
            Assert.False((atLimit with { UncompressedSize = 1000, StoredSize = 1001 }).IsValid);
        }
    }

    [Fact]
    public void TheBundleTotalHoldsThreeFullFilesAndAPartialFourthBesideItsMembers()
    {
        // Distinct hashes throughout, so nothing is deduplicated.
        const long glamourerBytes = 1024;
        const long metaBytes = 512;
        var glamourer = new AppearanceBlobRef(ContentHash.Of([0xF0]), glamourerBytes);
        var meta = new AppearanceBlobRef(ContentHash.Of([0xF1]), metaBytes);
        var full = Enumerable.Range(0, 3)
            .Select(index => new AppearanceFileEntry($"chara/f/{index}.tex",
                new AppearanceBlobRef(ContentHash.Of([(byte)index]), AppearanceLimits.MaximumBlobBytes)))
            .ToArray();
        var partial = AppearanceLimits.MaximumBundleBytes - 3 * AppearanceLimits.MaximumBlobBytes - glamourerBytes - metaBytes;
        Assert.True(partial is > 0 and < AppearanceLimits.MaximumBlobBytes);

        AppearanceFileEntry Fourth(long size) => new("chara/f/3.tex", new AppearanceBlobRef(ContentHash.Of([3]), size));

        var exact = AppearanceBundleManifest.TryCreate(Owner, glamourer, meta, null, [.. full, Fourth(partial)], out var error);
        Assert.Null(error);
        Assert.Equal(AppearanceLimits.MaximumBundleBytes, exact!.TotalBytes);

        Assert.Null(AppearanceBundleManifest.TryCreate(Owner, glamourer, meta, null, [.. full, Fourth(partial + 1)], out error));
        Assert.Equal("The bundle is too large.", error);

        // Four full-size files never fit beside the mandatory Glamourer member.
        Assert.Null(AppearanceBundleManifest.TryCreate(Owner, new AppearanceBlobRef(ContentHash.Of([0xF0]), 1), null, null,
            [.. full, Fourth(AppearanceLimits.MaximumBlobBytes)], out error));
        Assert.Equal("The bundle is too large.", error);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void FormatsOneAndTwoKeepTheirMembersAt64MiBOnCreate(bool formatTwo)
    {
        ushort? race = formatTwo ? Viera : null;
        AppearanceFileEntry[] files = formatTwo ? GroupFiles() : [new(Top, Blob("top", AppearanceLimits.MaximumBlobBytes))];
        var limit = AppearanceLimits.MaximumLegacyMemberBytes;

        // At the bound: valid, beside a full-size redirected file in format 1.
        var atLimit = AppearanceBundleManifest.TryCreate(Owner, Blob("g", limit), Blob("meta", limit), Blob("cplus", limit), files, race, out var error);
        Assert.Null(error);
        Assert.Equal(formatTwo ? 2 : 1, atLimit!.FormatVersion);

        (AppearanceBlobRef Glamourer, AppearanceBlobRef? Meta, AppearanceBlobRef? Customize, string Reason)[] cases =
        [
            (Blob("g", limit + 1), null, null, "The Glamourer state is larger than 64 MiB."),
            (Blob("g", AppearanceLimits.MaximumBlobBytes), null, null, "The Glamourer state is larger than 64 MiB."),
            (Blob("g", 10), Blob("meta", limit + 1), null, "The Penumbra meta manipulations are larger than 64 MiB."),
            (Blob("g", 10), null, Blob("cplus", limit + 1), "The Customize+ profile is larger than 64 MiB."),
        ];
        foreach (var (glamourer, meta, customize, reason) in cases)
        {
            Assert.Null(AppearanceBundleManifest.TryCreate(Owner, glamourer, meta, customize, files, race, out error));
            Assert.Equal(reason, error);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void FormatsOneAndTwoKeepTheirMembersAt64MiBOnParse(bool formatTwo)
    {
        ushort? race = formatTwo ? Viera : null;
        var options = formatTwo ? AppearanceManifestReadOptions.AllowSkeletonGroups : AppearanceManifestReadOptions.FormatOneOnly;
        AppearanceFileEntry[] files = formatTwo ? GroupFiles() : [new(Top, Blob("top", 2048))];
        var glamourer = Blob("g", 10);
        var meta = Blob("meta", 7);
        var customize = Blob("cplus", 9);
        var manifest = AppearanceBundleManifest.TryCreate(Owner, glamourer, meta, customize, files, race, out var error)!;
        Assert.Null(error);
        var canonical = Encoding.UTF8.GetString(manifest.CanonicalBytes);
        Assert.NotNull(AppearanceBundleManifest.TryParse(manifest.CanonicalBytes, options, out error));

        (AppearanceBlobRef Member, string Reason)[] cases =
        [
            (glamourer, "The Glamourer state is larger than 64 MiB."),
            (meta, "The Penumbra meta manipulations are larger than 64 MiB."),
            (customize, "The Customize+ profile is larger than 64 MiB."),
        ];
        foreach (var (member, reason) in cases)
        {
            var original = $"{{\"hash\":\"{member.Hash.Value}\",\"size\":{member.Size}}}";
            Assert.Contains(original, canonical, StringComparison.Ordinal);
            // A received manifest declaring one byte over the bound, otherwise canonical.
            var over = canonical.Replace(original,
                $"{{\"hash\":\"{member.Hash.Value}\",\"size\":{AppearanceLimits.MaximumLegacyMemberBytes + 1}}}", StringComparison.Ordinal);
            Assert.Null(AppearanceBundleManifest.TryParse(Encoding.UTF8.GetBytes(over), options, out error));
            Assert.Equal(reason, error);
            // Exactly at the bound it is read.
            var at = canonical.Replace(original,
                $"{{\"hash\":\"{member.Hash.Value}\",\"size\":{AppearanceLimits.MaximumLegacyMemberBytes}}}", StringComparison.Ordinal);
            Assert.NotNull(AppearanceBundleManifest.TryParse(Encoding.UTF8.GetBytes(at), options, out error));
        }
    }

    [Fact]
    public void FormatThreeKeepsItsOwnMemberBounds()
    {
        var human = new AppearanceHumanPackage(Blob("facts", 100), Blob("reference", 200));
        Assert.NotNull(AppearanceBundleManifest.TryCreateHumanPackage(Owner, Blob("g", AppearanceLimits.MaximumHumanGlamourerBytes), null, null,
            [new(Top, Blob("top", AppearanceLimits.MaximumBlobBytes))], null, human, out var error));
        Assert.Null(error);
        Assert.Null(AppearanceBundleManifest.TryCreateHumanPackage(Owner, Blob("g", AppearanceLimits.MaximumHumanGlamourerBytes + 1), null, null,
            [], null, human, out error));
        Assert.Equal("The Glamourer state is too large for a human package.", error);
    }
}
