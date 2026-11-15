#if RSC_DEVELOPMENT
using RSyncStageCraft.Core.Appearance;
using RSyncStageCraft.Core.Connection;
using RSyncStageCraft.Core.Protocol;

namespace RSyncStageCraft.Core.Actors.Humans;

// I1 (Debug only): a human look is an own format-3 bundle in the normal
// appearance catalogue. Upload, Publish, Unpublish and Delete are four
// separate operations, each one request kind; none combines another. Nothing
// here touches the game, a provider or the local catalogue's files beyond
// the read-only holds an upload takes.

/// <summary>I1: the Upload entry gate, checked before any request.</summary>
public static class HumanUploadGate
{
    public const string NotSyncReady = "connect and wait until the connection is SyncReady";
    public const string NotSignedIn = "not signed in to the RSC server";

    /// <summary>
    /// Null when an upload may start: connected at <see cref="ServerConnectionState.SyncReady"/>
    /// and signed in. This is new in I1; the normal upload has only the
    /// transfer client's own gate and a valid owner.
    /// </summary>
    public static string? Refusal(ServerConnectionState state, RscUserId? self)
    {
        if (state != ServerConnectionState.SyncReady)
            return NotSyncReady;
        return self is { IsValid: true } ? null : NotSignedIn;
    }
}

/// <summary>What one Upload entry did.</summary>
public enum HumanLookUploadStatus
{
    /// <summary>Refused or failed before or during the upload; nothing was committed.</summary>
    NotUploaded,
    /// <summary>A new bundle: committed, private (unpublished), named with the entry's label.</summary>
    Uploaded,
    /// <summary>A new bundle: committed and private, but the name could not be set.</summary>
    UploadedUnnamed,
    /// <summary>The identical bundle already existed: nothing was edited; its name, publication and metadata are unchanged.</summary>
    AlreadyExisted,
    /// <summary>The identical bundle already existed, owned and unnamed: only its name was set.</summary>
    AlreadyExistedNamed,
}

public sealed record HumanLookUploadOutcome(HumanLookUploadStatus Status, ContentHash? BundleId, string Line);

/// <summary>I1: one row of the normal catalogue, classified through its manifest.</summary>
public sealed record HumanLookRow(AppearanceBundleSummary Bundle, int? FormatVersion, bool IsOwn)
{
    /// <summary>A format-3 bundle (a human package): a human look.</summary>
    public bool IsHumanLook => FormatVersion == AppearanceLimits.HumanPackageFormatVersion;

    /// <summary>Only an own, published human look may be placed in Actors (the server checks again).</summary>
    public bool CanUseInActors => IsHumanLook && IsOwn && Bundle.Published;

    /// <summary>Why "Make a Copy" is not offered for this row; null when the normal rules decide.</summary>
    public string? CopyRefusal => IsHumanLook ? HumanLookCatalogue.CopyDisabled : null;
}

/// <summary>I1: the normal catalogue operations on human looks, each a single request kind.</summary>
public static class HumanLookCatalogue
{
    public const string Kind = "Human look";
    public const string CopyDisabled = "A human look is used for human actors; it cannot be copied into Glamourer.";
    public const string CopyUnclassified = "This entry's format could not be read yet, so Make a Copy is not offered; press Refresh.";
    public const string StillReferenced =
        "A human actor placed from this look still uses it. Delete that actor in Actors first; nothing was changed.";

    /// <summary>
    /// Uploads a built package as an own bundle and never publishes it. The
    /// members are written as temporary cache files and the entry's files are
    /// held in the local store (read only) while they are sent, both released
    /// before this returns. Naming follows the normal upload's rule: a new
    /// bundle gets the entry's label and stays unpublished; an identical
    /// existing bundle that is the owner's and unnamed gets only the name;
    /// any other identical existing bundle is left exactly as it is.
    /// </summary>
    public static async Task<HumanLookUploadOutcome> UploadAsync(HumanSharedPackage package, string label, RscUserId self,
        HumanCatalogueStore store, AppearanceBlobCache cache, AppearanceTransferClient transfer, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(package);
        ArgumentNullException.ThrowIfNull(store);
        ArgumentNullException.ThrowIfNull(cache);
        ArgumentNullException.ThrowIfNull(transfer);
        var id = package.Manifest.BundleId;
        var name = label?.Trim() ?? string.Empty;
        var temporary = new List<string>();
        var stored = new List<HumanCatalogueHold>();
        AppearanceTransferResult upload;
        var missing = -1;
        try
        {
            var sources = new Dictionary<ContentHash, string>();
            foreach (var (hash, bytes) in package.MemberBytes)
            {
                var path = cache.NewTemporaryPath(hash, "hv6");
                await File.WriteAllBytesAsync(path, bytes, cancellationToken).ConfigureAwait(false);
                temporary.Add(path);
                sources[hash] = path;
            }
            foreach (var blob in package.StoredFiles)
            {
                var (hold, problem) = await store.HoldAsync(blob, cancellationToken).ConfigureAwait(false);
                if (hold is null)
                    return new(HumanLookUploadStatus.NotUploaded, null,
                        $"upload refused: a stored file of the entry {problem} ({blob.Hash[..8]}). Nothing was uploaded.");
                stored.Add(hold);
                if (ContentHash.TryParse(hold.Hash, out var hash))
                    sources[hash] = hold.FilePath;
            }
            upload = await transfer.UploadBundleAsync(package.Manifest, sources, cancellationToken: cancellationToken,
                missing: count => missing = count).ConfigureAwait(false);
        }
        finally
        {
            foreach (var hold in stored)
                hold.Dispose();
            foreach (var path in temporary)
            {
                try
                {
                    File.Delete(path);
                }
                catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
                {
                    // The cache removes its temporary files at the next start.
                }
            }
        }
        var shortId = package.ShortId;
        if (upload.Status != AppearanceTransferStatus.Succeeded)
            return new(HumanLookUploadStatus.NotUploaded, null, $"upload failed: the upload ended {upload.Status}. Nothing was committed or published.");
        var counts = $"format 3, {package.Manifest.Blobs.Count} blob(s), {Math.Max(missing, 0)} uploaded, " +
            $"Customize+ {(package.ProfileIncluded ? "included" : "none")}";
        if (upload.AlreadyExisted)
        {
            // The identical bundle is the existing entry: its publication and metadata stay as they are.
            var list = await transfer.ListBundlesAsync(CancellationToken.None).ConfigureAwait(false);
            var existing = list.Bundles.FirstOrDefault(bundle => bundle.BundleId == id);
            if (existing is { Name.Length: 0 } && existing.Owner == self.Value && AppearanceAuthoring.IsValidName(name) &&
                (await transfer.UpdateBundleAsync(id, new AppearanceBundleEdit(Name: name), CancellationToken.None).ConfigureAwait(false)).Succeeded)
                return new(HumanLookUploadStatus.AlreadyExistedNamed, id,
                    $"bundle {shortId} already existed unnamed ({counts}); it was given the entry's label. Its published state is unchanged.");
            return new(HumanLookUploadStatus.AlreadyExisted, id,
                $"bundle {shortId} already existed ({counts}); nothing was changed: its name and published state are as they were.");
        }
        // The name is mutable metadata outside the bundle id; the new bundle is unpublished either way.
        var named = AppearanceAuthoring.IsValidName(name) &&
            (await transfer.UpdateBundleAsync(id, new AppearanceBundleEdit(Name: name), CancellationToken.None).ConfigureAwait(false)).Succeeded;
        return named
            ? new(HumanLookUploadStatus.Uploaded, id, $"uploaded as bundle {shortId} ({counts}); private until you publish it.")
            : new(HumanLookUploadStatus.UploadedUnnamed, id, $"uploaded as bundle {shortId} ({counts}), but the name could not be set; it is private and unnamed.");
    }

    /// <summary>Publish: only <c>Published: true</c> is sent.</summary>
    public static Task<AppearanceTransferResult> PublishAsync(AppearanceTransferClient transfer, ContentHash bundleId, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(transfer);
        return transfer.UpdateBundleAsync(bundleId, new AppearanceBundleEdit(Published: true), cancellationToken);
    }

    /// <summary>Unpublish: only <c>Published: false</c> is sent; the stored look stays in the catalogue (never deleted here).</summary>
    public static Task<AppearanceTransferResult> UnpublishAsync(AppearanceTransferClient transfer, ContentHash bundleId, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(transfer);
        return transfer.UpdateBundleAsync(bundleId, new AppearanceBundleEdit(Published: false), cancellationToken);
    }

    /// <summary>Delete: the only operation here that sends a delete. The caller confirms it first.</summary>
    public static Task<AppearanceTransferResult> DeleteAsync(AppearanceTransferClient transfer, ContentHash bundleId, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(transfer);
        return transfer.DeleteBundleAsync(bundleId, cancellationToken);
    }

    /// <summary>
    /// The text shown after Publish, Unpublish or Delete on a human look. A
    /// 409 is shown as its reason (a human actor still uses the look); nothing
    /// is retried.
    /// </summary>
    public static string Outcome(AppearanceTransferResult result, string success)
    {
        ArgumentNullException.ThrowIfNull(result);
        if (result.Succeeded)
            return success;
        return result.Status == AppearanceTransferStatus.StillReferenced ? StillReferenced : result.Message;
    }

    /// <summary>Classifies one listed bundle by its manifest's format (null when the manifest could not be read).</summary>
    public static HumanLookRow Classify(AppearanceBundleSummary bundle, AppearanceBundleManifest? manifest, RscUserId? self)
    {
        ArgumentNullException.ThrowIfNull(bundle);
        return new(bundle, manifest?.FormatVersion, self is { IsValid: true } me && bundle.Owner == me.Value);
    }

    /// <summary>
    /// Lists the catalogue and reads each bundle's manifest (no blobs) with
    /// <see cref="AppearanceManifestReadOptions.AllowHumanPackages"/>, the
    /// listing carrying no format. A manifest that cannot be read leaves its
    /// row unclassified (never a human look).
    /// </summary>
    public static async Task<(AppearanceTransferResult Result, IReadOnlyList<HumanLookRow> Rows)> LoadAsync(
        AppearanceTransferClient transfer, RscUserId? self, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(transfer);
        var list = await transfer.ListBundlesAsync(cancellationToken).ConfigureAwait(false);
        if (!list.Result.Succeeded)
            return (list.Result, []);
        var rows = new List<HumanLookRow>(list.Bundles.Count);
        foreach (var bundle in list.Bundles)
        {
            var read = await transfer.GetManifestAsync(bundle.BundleId, cancellationToken, AppearanceManifestReadOptions.AllowHumanPackages)
                .ConfigureAwait(false);
            rows.Add(Classify(bundle, read.Manifest, self));
        }
        return (list.Result, rows);
    }
}
#endif
