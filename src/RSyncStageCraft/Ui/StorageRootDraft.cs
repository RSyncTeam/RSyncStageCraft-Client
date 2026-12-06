using RSyncStageCraft.Core.Appearance;
using RSyncStageCraft.Core.Storage;

namespace RSyncStageCraft.Ui;

/// <summary>Storage UI r1: what the root directory draft would do if applied now.</summary>
internal enum StorageDraftState
{
    /// <summary>The draft names the data root in use (or is empty on the older default): nothing to apply.</summary>
    Unchanged,
    /// <summary>The draft cannot be a data root; <see cref="StorageDraftCheck.Refusal"/> says why.</summary>
    Invalid,
    /// <summary>The draft may be applied: the full check, the scan and the switch then run.</summary>
    Ready,
}

/// <summary>Storage UI r1: a draft's per-frame check: its state, its normalized root when ready, and why not when invalid.</summary>
internal readonly record struct StorageDraftCheck(StorageDraftState State, string? Root, string? Refusal);

/// <summary>
/// Storage UI r1 (Codex's transition brief): the root directory field's
/// draft. It is filled from the data root in use, and filled again only when
/// that root changes while the draft was not edited, so opening Settings
/// never changes the live data root or an edited draft. Its per-frame check
/// (<see cref="Check"/>) is syntactic and overlap-only: no file system call
/// (the drive, link, ownership and emptiness checks run only when the draft
/// is applied, through <c>StorageLocationRun.CheckRoot</c>).
/// </summary>
internal sealed class StorageRootDraft
{
    /// <summary>The default data root that "Restore default" targets.</summary>
    internal const string DefaultRoot = StorageLayout.NewInstallationRoot;

    internal const string OverlapsSettings =
        "That folder overlaps the plugin's settings folder, where configuration and credentials stay; choose another folder.";
    internal const string OverlapsActive = "That folder is inside, or contains, the data root in use; choose a separate folder.";

    private bool filled;
    private string? filledFrom;

    /// <summary>The field's text (ImGui edits it in place).</summary>
    internal string Text = string.Empty;

    /// <summary>The data root the draft was last filled from (null: the older default, or never filled).</summary>
    internal string? FilledFrom => filledFrom;

    /// <summary>
    /// Each frame the field is drawn: fills the draft from <paramref name="activeRoot"/>
    /// the first time, and again when the data root in use has changed and
    /// the draft still shows the earlier one.
    /// </summary>
    internal void Observe(string? activeRoot)
    {
        if (filled && SameText(filledFrom, activeRoot))
            return;
        var untouched = !filled || Text == (filledFrom ?? string.Empty);
        filled = true;
        filledFrom = activeRoot;
        if (untouched)
            Text = activeRoot ?? string.Empty;
    }

    /// <summary>Back to the data root in use.</summary>
    internal void Revert() => Text = filledFrom ?? string.Empty;

    /// <summary>The per-frame check (string work only; no file system call).</summary>
    internal static StorageDraftCheck Check(string? text, string? activeRoot, string configDirectory)
    {
        if (string.IsNullOrWhiteSpace(text) && activeRoot is null)
            return new(StorageDraftState.Unchanged, null, null);
        if (StorageDestination.Normalize(text, out var refusal) is not { } full)
            return new(StorageDraftState.Invalid, null, refusal);
        var active = activeRoot is null ? null : StorageDestination.Normalize(activeRoot, out _);
        if (active is not null && string.Equals(full, active, StringComparison.OrdinalIgnoreCase))
            return new(StorageDraftState.Unchanged, full, null);
        if (StorageDestination.Normalize(configDirectory, out _) is { } settings && StorageDestination.Overlaps(full, settings))
            return new(StorageDraftState.Invalid, null, OverlapsSettings);
        if (active is not null && StorageDestination.Overlaps(full, active))
            return new(StorageDraftState.Invalid, null, OverlapsActive);
        return new(StorageDraftState.Ready, full, null);
    }

    /// <summary>"Restore default" is offered while a data root can be chosen and the one in use is not the default.</summary>
    internal static bool OffersDefault(bool canChoose, string? activeRoot) =>
        canChoose && !(activeRoot is not null && StorageDestination.Normalize(activeRoot, out _) is { } active &&
            string.Equals(active, StorageDestination.Normalize(DefaultRoot, out _), StringComparison.OrdinalIgnoreCase));

    /// <summary>
    /// After the read-only scan: a switch that needs no further question
    /// (a complete scan, no retention record, a readable catalogue id) starts
    /// at once; any other result is shown and confirmed first.
    /// </summary>
    internal static bool SwitchesWithoutAsking(StorageScanResult scan) =>
        scan.Complete && scan.Retention == StorageScanRetention.None && !scan.CatalogueIdUnreadable;

    private static bool SameText(string? left, string? right) => string.Equals(left, right, StringComparison.Ordinal);
}

/// <summary>Storage UI r1: the compact use lines, bound to the data root they were measured at.</summary>
internal static class StorageUsageText
{
    internal const string NotListed = "not listed yet";
    internal const string NotListedNote =
        "Shown after the saved looks of this data root are listed (Appearances lists them when it is shown, and after Scan/Refresh or a data root change).";

    /// <summary>
    /// The saved looks' use: shown only when it was listed at the data root,
    /// catalogue and generation in use now; otherwise "not listed yet" (after a
    /// switch the earlier root's figures are never shown).
    /// </summary>
    internal static string SavedLooks(AppearanceCatalogueUsage? usage, StorageCommitRecord? current) =>
        usage is { Commit: { } listedAt } && current is not null && listedAt == current
            ? $"{AppearanceCaptureText.Size(usage.UsedBytes)} of {AppearanceCaptureText.Size(usage.LimitBytes)}"
            : NotListed;

    /// <summary>The download cache's use (the current session's own cache, so always the data root in use).</summary>
    internal static string DownloadCache(long totalBytes, long limitBytes, int entries) =>
        $"{AppearanceCaptureText.Size(totalBytes)} of {AppearanceCaptureText.Size(limitBytes)} · {entries} file(s)";
}
