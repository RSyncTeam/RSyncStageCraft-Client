using System.Diagnostics;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface.Utility.Raii;
using RSyncStageCraft.Core.Appearance;
using RSyncStageCraft.Core.Storage;

namespace RSyncStageCraft.Ui;

/// <summary>
/// T-1: Settings, Storage. This PC's two stores, each with its location, its
/// use and limit, and Open folder: the saved looks (the human looks' local
/// store; its use is from the last Load saved looks, so nothing is read from
/// disk here) and the download cache (its in-memory use). The connected
/// server's quota is not shown here; Appearances shows it as server storage.
/// r6 (design section 7): the data root line with Change… and the locations
/// used with "Use this data root" (live data root, design r6 section 4: a
/// change applies at once after a read-only scan and a confirmation; a hand
/// copy only as "Use as a separate copy"), the data root's mode with
/// Scan/Refresh and the confirmed explicit actions, a leftover redirect of a
/// test build (shown, never applied), "Copy my saved looks here" (S1's move,
/// at the next load), the root offers
/// of 2.1 and 2.2, and compression without reloads: "Compress RSC files",
/// the one-time upgrade notice (D-A), "Decompress stored files" with its
/// scope, "Check stored files", the status line, a STOP with "Remove these
/// saved looks" (D-E), and the old downloads with "Clear old downloads".
/// Every action goes through <see cref="StorageLocationRun"/> or the
/// connection; this section itself reads or changes no file. Each action that
/// deletes, hands over or changes stored files asks for a confirmation first.
/// </summary>
internal sealed class StorageSection
{
    private static readonly System.Numerics.Vector4 Waiting = new(0.95f, 0.8f, 0.35f, 1f);

    internal const string SavedLooksTitle = "Saved looks (this PC)";
    internal const string DownloadCacheTitle = "Download cache (this PC)";
    internal const string ServerNote =
        "The connected server's storage for My appearances is shown in Appearances, under Shared looks, as server storage.";
    internal const string NotListed = "Use: not known yet (press Load saved looks in Appearances).";
    internal const string CacheNote =
        "Files downloaded for looks that others share. They are kept up to the limit; files a shown actor uses are kept.";

    internal const string LocationTitle = "Data root (saved looks and downloads)";
    internal const string OlderDefault = "Settings folder (older default)";
    internal const string RedirectNote =
        "\"Use this data root\" changes the data root at once, with no reload: saved looks and downloads are read from that folder " +
        "from then on. Nothing is moved, copied or deleted, and the old data root stays as it is (its download cache stays on disk until " +
        "you clear it). Actors already shown stay drawn from the old data root until they are removed. " +
        "Configuration and credentials stay in the plugin's settings folder.";
    internal const string ManagedNote =
        "RSC keeps the downloads here within their limit and removes its own leftover and damaged files on its own.";
    internal const string HandsOffNote =
        "This folder holds files RSC did not write, so RSC never deletes anything here on its own: only the actions below, " +
        "each after a confirmation, remove files.";
    internal const string SeparateCopyNote =
        "Those saved looks are a copy of a data root RSC already knows. \"Use as a separate copy\" gives the copy its own new " +
        "catalogue id, so the two are kept apart from then on; nothing else in the folder is changed.";
    internal const string OlderDefaultNote =
        "The settings folder's older default cannot be changed to while the game runs; choose a folder instead.";

    private static readonly TimeSpan ScanAge = TimeSpan.FromMinutes(2);
    internal const string CopyNote =
        "\"Copy my saved looks here\" copies your saved looks into an empty or new folder when the plugin next loads, verifies them, " +
        "then switches over; the old folder is kept, marked as moved, and never used again. Appearances are unavailable during that load. " +
        "Downloads are not copied.";
    internal const string DowngradeNote =
        "After a data root change or a copy, do not go back to an older RSyncStageCraft build: it does not know about the new data root.";
    internal const string TakeOverNote =
        "Take over only if no other installation on this PC uses that folder with an older RSyncStageCraft build: an older build takes no " +
        "root lock, so a take-over could succeed while it is still using the folder. An installation that is running this build holds the " +
        "folder, and the take-over is then refused.";

    internal const string CompressionTitle = "Compression (NTFS, optional)";
    internal const string CompressionNote =
        "Compression saves disk space only: the limits above still count each file's full size. \"Compress RSC files\" applies at once, " +
        "with no reload: new files are compressed from then on, and existing files in RSC's own folders are compressed in the background, " +
        "one at a time, while appearances are not in use. Turning it off stops compressing new files; nothing is decompressed " +
        "automatically. Each changed file is checked against its hash; a mismatch stops the work and keeps the file as found.";
    internal const string DecompressScope =
        "Decompresses every saved-look and download file in the folders RSC compressed at this data root. It cannot tell a file RSC " +
        "compressed from one you compressed yourself in the same folders, so it decompresses both. Files in folders you compressed " +
        "yourself, or that RSC could not tell were its own, are left as they are.";
    internal const string UpgradeNotice =
        "This build compresses existing files in the background while \"Compress RSC files\" is on. Your setting was already on in an " +
        "earlier build, so nothing existing is compressed until you confirm.";

    private string? message;
    private string? locationMessage;
    private string? compressionMessage;
    private string folderDraft = string.Empty;
    private string? confirming;
    private bool noOlderBuild;
    // r6 live data root: the scan or change running off the framework thread, its result line, the scanned root, a hand copy.
    private Task? busy;
    private CancellationTokenSource? busyCancel;
    private string? finished;
    private ScannedRoot? scanned;
    private string? handCopyRoot;

    internal void Draw(PluginConnection connection)
    {
        using var id = ImRaii.PushId("storage");
        ImGui.PushTextWrapPos(0f);
        ImGui.TextDisabled(ServerNote);

        ImGui.Spacing();
        ImGui.TextUnformatted(SavedLooksTitle);
        if (connection.HumanAppearanceDebug is { CatalogueRoot: { } catalogueRoot } run)
        {
            ImGui.TextDisabled("Location: " + catalogueRoot);
            var usage = run.Debug.Snapshot().Usage;
            if (usage is { } used)
                ImGui.TextUnformatted($"Use: {AppearanceCaptureText.Size(used.UsedBytes)} of {AppearanceCaptureText.Size(used.LimitBytes)} (at the last Load saved looks)");
            else
                ImGui.TextDisabled(NotListed);
            OpenFolder("Open folder##saved-looks", catalogueRoot);
        }
        else
        {
            ImGui.TextDisabled(connection.HumanAppearanceDebug is null
                ? "Saved looks are unavailable on this client."
                : "Saved looks are unavailable: no data root is in use (see below).");
        }

        ImGui.Spacing();
        ImGui.TextUnformatted(DownloadCacheTitle);
        if (connection.AppearanceCache is { } cache)
        {
            ImGui.TextDisabled("Location: " + cache.Root);
            var usage = cache.Usage;
            ImGui.TextUnformatted($"Use: {AppearanceCaptureText.Size(usage.TotalBytes)} of {AppearanceCaptureText.Size(usage.LimitBytes)} · " +
                $"{usage.Entries} file(s), {usage.InUseEntries} in use");
            ImGui.TextDisabled(CacheNote);
            OpenFolder("Open folder##download-cache", cache.Root);
        }
        else
        {
            ImGui.TextDisabled("The download cache is unavailable: its folder could not be prepared.");
        }

        if (message is { } text)
            ImGui.TextColored(Waiting, text);

        ImGui.Spacing();
        DrawLocation(connection);
        ImGui.Spacing();
        DrawCompression(connection);
        ImGui.Spacing();
        DrawOldDownloads(connection.Storage);
        ImGui.PopTextWrapPos();
    }

    /// <summary>
    /// r6: the data root, what this load did, the root offers, the locations
    /// used, and the live data-root change (design r6, sections 2 to 4 and 7):
    /// a typed folder or a known location is checked, scanned read-only, shown,
    /// and changed to at once after a confirmation.
    /// </summary>
    private void DrawLocation(PluginConnection connection)
    {
        var storage = connection.Storage;
        TakeFinished();
        ImGui.TextUnformatted(LocationTitle);
        var startup = storage.Startup;
        ImGui.TextDisabled(!storage.Ready && startup.Kind == StorageStartupKind.Unavailable
            ? "Data root: unavailable for this load."
            : "Data root: " + (storage.ActiveRoot ?? OlderDefault));
        foreach (var note in startup.Notes)
            ImGui.TextColored(Waiting, note);
        if (startup.Folders.Count != 0)
        {
            ImGui.TextDisabled("Folders involved (nothing in them was changed or deleted unless a line above says so):");
            foreach (var folder in startup.Folders)
                ImGui.TextDisabled("  " + folder);
        }
        if (storage.MoveText is { } moving)
            ImGui.TextColored(Waiting, moving);
        if (storage.Switching && storage.SwitchText is { } switchingText)
            ImGui.TextColored(Waiting, switchingText);
        if (Busy && busyCancel is { IsCancellationRequested: false } running && ImGui.Button("Cancel##storage-busy"))
            running.Cancel();
        DrawRootIssue(storage, startup.RootIssue);
        DrawSetupFolders(storage);
        DrawLeftoverRedirect(storage);

        if (storage.FirstLoadChoice is { } firstRoot)
        {
            ImGui.TextUnformatted("At the next reload: set up " + firstRoot + " as this installation's data root (every check runs again then).");
            if (ImGui.Button("Reload now##storage-first-reload"))
                locationMessage = connection.OpenReload()
                    ? "Dalamud's plugin list is open at this plugin: turn it off and on there to reload (or restart the game)."
                    : "The plugin list could not be opened; reload the plugin from Dalamud's plugin list, or restart the game.";
            ImGui.SameLine();
            if (ImGui.Button("Withdraw##storage-first-root"))
                locationMessage = storage.WithdrawFirstLoadChoice() ?? "Withdrawn: the next reload uses the default data root again.";
        }
        var (hasPending, pendingRoot) = storage.Pending;
        if (hasPending)
        {
            ImGui.TextUnformatted("At the next load: " + (pendingRoot is null ? "copy saved looks back to the settings folder." : "copy saved looks to " + pendingRoot + "."));
            if (ImGui.Button("Cancel the pending copy"))
                locationMessage = storage.Withdraw() ? "The pending copy was cancelled." : "The pending copy could not be cancelled.";
        }

        if (!storage.Ready && storage.CanRecoverRoot)
        {
            // Design section 2.4 and r6 section 4: the load could not use its data root, so "Choose a data root" is offered here.
            // With a location record it is a live change (checked, scanned and confirmed like any other); a new installation's
            // first data root is only recorded, and every check runs at the next reload. Nothing is created or copied now.
            ImGui.TextDisabled("Choose a data root:");
            ImGui.InputText("Folder##storage-recover-root", ref folderDraft, StorageDestination.MaximumRootLength);
            if (ImGui.Button("Use this data root##storage-recover-use"))
                CheckAndScan(storage, folderDraft, separateCopy: false, again: false);
        }
        if (storage.Ready)
        {
            var known = storage.KnownLocations().Where(location => !StorageLayout.SameRoot(location.Root, storage.ActiveRoot)).ToList();
            if (known.Count != 0)
                ImGui.TextDisabled("Locations used before:");
            foreach (var location in known)
            {
                using var row = ImRaii.PushId("location-" + location.CatalogueId + (location.Root ?? "-"));
                ImGui.TextUnformatted("  " + (location.Root ?? OlderDefault) + (location.LastUsedUtcTicks > 0
                    ? $" (last used {new DateTime(location.LastUsedUtcTicks, DateTimeKind.Utc).ToLocalTime():yyyy-MM-dd})"
                    : string.Empty));
                if (location.Root is { } knownRoot)
                {
                    ImGui.SameLine();
                    if (ImGui.Button("Use this data root"))
                        CheckAndScan(storage, knownRoot, separateCopy: false, again: false);
                }
                else
                {
                    ImGui.TextDisabled("  " + OlderDefaultNote);
                }
            }
            ImGui.InputText("Folder##storage-root", ref folderDraft, StorageDestination.MaximumRootLength);
            if (ImGui.Button("Change…##storage-change"))
                CheckAndScan(storage, folderDraft, separateCopy: false, again: false);
            ImGui.SameLine();
            if (ImGui.Button("Copy my saved looks here"))
                locationMessage = storage.Choose(folderDraft) ?? "Recorded: saved looks are copied there when the plugin next loads.";
        }
        if (handCopyRoot is { } copy)
        {
            ImGui.TextDisabled(SeparateCopyNote);
            if (ImGui.Button("Use as a separate copy##storage-separate-copy"))
                CheckAndScan(storage, copy, separateCopy: true, again: false);
            ImGui.SameLine();
            if (ImGui.Button("Cancel##storage-separate-copy"))
                handCopyRoot = null;
        }
        DrawScanned(storage);
        if (locationMessage is { } said)
            ImGui.TextColored(Waiting, said);
        DrawDataRootActions(storage);
        ImGui.TextDisabled(RedirectNote);
        ImGui.TextDisabled(CopyNote);
        ImGui.TextDisabled(DowngradeNote);
    }

    /// <summary>
    /// Steps 2 and 3 (design r6, section 2): the checks on the framework thread
    /// (Penumbra's mod folder is read here, once), then the read-only scan off
    /// it. Without a location record only a first data root is recorded.
    /// </summary>
    private void CheckAndScan(StorageLocationRun storage, string root, bool separateCopy, bool again)
    {
        Volatile.Write(ref scanned, null);
        handCopyRoot = null;
        if (Busy || storage.Switching)
        {
            locationMessage = "Wait until the current storage step has finished.";
            return;
        }
        if (!storage.HasLocationRecord())
        {
            locationMessage = storage.ChooseFirstRoot(root) ?? "Recorded: this data root is set up at the next reload (every check runs then).";
            return;
        }
        var modFolder = storage.ModFolder();
        if (storage.CheckRoot(root, modFolder, separateCopy, out var isHandCopy) is { } refusal)
        {
            if (isHandCopy && !separateCopy)
                handCopyRoot = root;
            locationMessage = Sentence(refusal);
            return;
        }
        Background(storage, again ? "The scan was older than 2 minutes; scanning " + root + " again (read only)..." : "Scanning " + root + " (read only)...",
            token =>
            {
                var scan = storage.ScanRoot(root, token);
                // A cancelled scan is shown as incomplete (it says so); the owner may scan again.
                Volatile.Write(ref scanned, new ScannedRoot(root, separateCopy, scan));
                return Task.FromResult(string.Empty);
            });
    }

    /// <summary>The scan's result and the confirmation. A scan older than 2 minutes runs again first.</summary>
    private void DrawScanned(StorageLocationRun storage)
    {
        if (Volatile.Read(ref scanned) is not { } found)
            return;
        using var block = ImRaii.PushId("scanned");
        ImGui.TextUnformatted("Use " + found.Root + " as the data root?");
        ImGui.TextDisabled(found.Scan.Describe());
        ImGui.TextDisabled(found.Scan.WillBeMode == StorageRootMode.HandsOff ? HandsOffNote : ManagedNote);
        if (found.SeparateCopy)
            ImGui.TextDisabled(SeparateCopyNote);
        if (ImGui.Button("Use this data root##storage-confirm-switch"))
        {
            if (DateTime.UtcNow - found.Scan.FinishedUtc > ScanAge)
                CheckAndScan(storage, found.Root, found.SeparateCopy, again: true);
            else
                Switch(storage, found);
        }
        ImGui.SameLine();
        if (ImGui.Button("Cancel##storage-confirm-switch"))
            Volatile.Write(ref scanned, null);
    }

    /// <summary>Step 4 onwards, off the framework thread (<see cref="StorageLocationRun.SwitchAsync"/>).</summary>
    private void Switch(StorageLocationRun storage, ScannedRoot found)
    {
        Volatile.Write(ref scanned, null);
        if (Busy || storage.Switching)
        {
            locationMessage = "Wait until the current storage step has finished.";
            return;
        }
        var modFolder = storage.ModFolder();
        Background(storage, "Changing the data root to " + found.Root + "...", async token =>
            await storage.SwitchAsync(found.Root, found.Scan.WillBeMode, found.SeparateCopy, modFolder, token).ConfigureAwait(false)
                is { } refusal
                ? "The data root was not changed. " + Sentence(refusal)
                : "Saved looks and downloads now use " + found.Root + ". Nothing was moved, copied or deleted.");
    }

    /// <summary>A leftover redirect record of an earlier test build: shown, never applied, with "Use this data root" and "Dismiss".</summary>
    private void DrawLeftoverRedirect(StorageLocationRun storage)
    {
        var (present, root) = storage.LeftoverRedirect();
        if (!present)
            return;
        ImGui.TextColored(Waiting, "A data root was chosen by an earlier test build" + (root is null ? string.Empty : ": " + root) +
            ". It is not applied; this build changes the data root at once instead.");
        if (root is not null)
        {
            if (ImGui.Button("Use this data root##storage-leftover"))
                CheckAndScan(storage, root, separateCopy: false, again: false);
            ImGui.SameLine();
        }
        if (ImGui.Button("Dismiss##storage-leftover"))
            locationMessage = storage.DismissRedirect() ? "Dismissed; nothing else was changed." : "It could not be dismissed.";
    }

    /// <summary>
    /// Design r6, sections 3 and 7: the current data root's mode, Scan/Refresh
    /// and the explicit actions. Each action that deletes asks for a
    /// confirmation first and runs as one storage operation off the framework thread.
    /// </summary>
    private void DrawDataRootActions(StorageLocationRun storage)
    {
        if (storage.Sessions.Current is not { } session)
            return;
        var handsOff = session.Cache.Mode == AppearanceCacheMode.HandsOff;
        ImGui.TextDisabled(handsOff ? "Mode: hands-off. " + HandsOffNote : "Mode: managed. " + ManagedNote);
        if (ImGui.Button("Scan/Refresh##storage-refresh"))
            Background(storage, "Scanning the data root (read only)...",
                async token => DescribeRefresh(await storage.ScanAndRefreshAsync(token).ConfigureAwait(false)));
        Confirmed(storage, "clear-unused", "Clear unused downloads", "Removes downloaded files that no shown actor uses. Saved looks are not touched.",
            storage.ClearUnusedDownloadsAsync);
        ImGui.SameLine();
        Confirmed(storage, "remove-damaged", "Remove damaged downloads", "Removes the downloads that failed their check here. Saved looks are not touched.",
            storage.RemoveDamagedDownloadsAsync);
        Confirmed(storage, "remove-temporary", "Remove leftover temporary files",
            "Removes only files with RSC's own temporary names in the download and saved-look folders; any other file there is kept.",
            storage.RemoveLeftoverTemporaryFilesAsync);
        if (handsOff && session.Root is not null)
            Confirmed(storage, "manage", "Let RSC manage this data root",
                $"RSC then keeps the downloads within their limit on its own. Now up to {AppearanceCaptureText.Size(storage.BytesAboveLimit)} of downloads " +
                "above the limit are removed, and damaged downloads are removed. Saved looks are not touched.",
                storage.ManageRootAsync);
        if (session.Refusals.StaleRetention)
            Confirmed(storage, "stale-retention", "Clear the stale retention record",
                "The game process it names has ended. Only that record is removed; spawn and capture are then checked again.",
                storage.ClearStaleRetentionAsync);
    }

    /// <summary>One explicit action: its button, then its confirmation (what it does), then the action in the background.</summary>
    private void Confirmed(StorageLocationRun storage, string key, string label, string explanation, Func<CancellationToken, Task<string>> action)
    {
        using var row = ImRaii.PushId("action-" + key);
        if (confirming != key)
        {
            if (ImGui.Button(label))
                confirming = key;
            return;
        }
        ImGui.TextDisabled(explanation);
        if (ImGui.Button("Confirm: " + label))
        {
            confirming = null;
            Background(storage, label + "...", action);
        }
        ImGui.SameLine();
        if (ImGui.Button("Cancel"))
            confirming = null;
    }

    private bool Busy => busy is { IsCompleted: false };

    /// <summary>
    /// Runs one scan, change or action off the framework thread; its result
    /// line is shown when it has ended. Cancel (shown while it runs) and the
    /// unload cancel it: a scan stops and says it is incomplete, an action or
    /// a change still waiting is refused, and a change past its commit finishes.
    /// </summary>
    private void Background(StorageLocationRun storage, string label, Func<CancellationToken, Task<string>> work)
    {
        if (Busy)
        {
            locationMessage = "Wait until the current storage step has finished.";
            return;
        }
        locationMessage = label;
        busyCancel?.Dispose();
        var cancel = busyCancel = CancellationTokenSource.CreateLinkedTokenSource(storage.Stopping);
        busy = Task.Run(async () =>
        {
            string said;
            try
            {
                said = await work(cancel.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                said = "Cancelled; nothing more was changed.";
            }
            catch (Exception exception) when (exception is not OutOfMemoryException)
            {
                // The type only: an exception message may name a path.
                said = $"That step stopped unexpectedly ({exception.GetType().Name}).";
            }
            Volatile.Write(ref finished, said);
        });
    }

    /// <summary>On the framework thread: the ended step's line replaces its waiting line (an empty line clears it).</summary>
    private void TakeFinished()
    {
        if (busy is not { IsCompleted: true })
            return;
        busy = null;
        busyCancel?.Dispose();
        busyCancel = null;
        var said = Interlocked.Exchange(ref finished, null);
        locationMessage = string.IsNullOrEmpty(said) ? null : said;
    }

    private static string DescribeRefresh((AppearanceCacheRebuild? Rebuild, StorageScanResult? Scan, string? Refusal) result)
    {
        if (result.Refusal is { } refusal)
            return Sentence(refusal);
        var parts = new List<string>();
        if (result.Rebuild is { } rebuild)
            parts.Add(rebuild.Complete
                ? $"Downloads recounted: {rebuild.Usage.Entries} file(s), {AppearanceCaptureText.Size(rebuild.Usage.TotalBytes)}."
                : "The downloads could not be recounted completely; new downloads are refused until a complete recount (press Scan/Refresh again).");
        if (result.Scan is { } scan)
            parts.Add(scan.Describe());
        parts.Add("Nothing was deleted. The saved-look list is read again when Appearances is next shown.");
        return string.Join(" ", parts);
    }

    /// <summary>A refusal as a sentence: a capital first letter and a final full stop.</summary>
    private static string Sentence(string text)
    {
        if (text.Length == 0)
            return text;
        var sentence = char.ToUpperInvariant(text[0]) + text[1..];
        return sentence.EndsWith('.') ? sentence : sentence + ".";
    }

    private sealed record ScannedRoot(string Root, bool SeparateCopy, StorageScanResult Scan);

    /// <summary>r6 (2.1, 2.2, 2.4, D-G): what this load could not use, with its offer. A take-over needs a confirmation.</summary>
    private void DrawRootIssue(StorageLocationRun storage, StorageRootIssue? issue)
    {
        if (issue is null)
            return;
        ImGui.TextColored(Waiting, $"The data root {issue.Root} could not be used: {issue.Reason}.");
        switch (issue.Offer)
        {
            case StorageRootOffer.TryAgain:
                if (ImGui.Button("Try again"))
                    locationMessage = storage.TryFirstLoadAgain() ?? "Recorded: the next reload tries again (three more attempts).";
                break;
            case StorageRootOffer.TakeOver:
                ImGui.TextDisabled(TakeOverNote);
                if (confirming != "take-over")
                {
                    if (ImGui.Button("Take over this data root"))
                        confirming = "take-over";
                }
                else
                {
                    if (ImGui.Button("Confirm take-over"))
                    {
                        confirming = null;
                        locationMessage = storage.TakeOver(issue.Root) ?? "This installation now owns the data root; reload to use it.";
                    }
                    ImGui.SameLine();
                    if (ImGui.Button("Cancel##take-over"))
                        confirming = null;
                }
                break;
        }
        if (issue.Offer is StorageRootOffer.ChooseRoot or StorageRootOffer.TakeOver)
            ImGui.TextDisabled("Or choose another data root below.");
    }

    /// <summary>r6 (2.2): unfinished setup folders are kept and listed; removal only with every proof, after a confirmation.</summary>
    private void DrawSetupFolders(StorageLocationRun storage)
    {
        var folders = storage.SetupFolders();
        if (folders.Count == 0)
            return;
        ImGui.TextDisabled("Unfinished setup folders (kept; nothing removes them automatically):");
        foreach (var (staging, refusal) in folders)
        {
            using var row = ImRaii.PushId("setup-" + staging);
            ImGui.TextUnformatted("  " + staging);
            if (refusal is not null)
            {
                ImGui.TextDisabled("  Listed only: " + refusal + ".");
                continue;
            }
            ImGui.SameLine();
            var key = "remove-" + staging;
            if (confirming != key)
            {
                if (ImGui.Button("Remove unfinished setup folder"))
                    confirming = key;
            }
            else
            {
                if (ImGui.Button("Confirm removal"))
                {
                    confirming = null;
                    locationMessage = storage.RemoveSetupFolder(staging) ?? "The unfinished setup folder was removed.";
                }
                ImGui.SameLine();
                if (ImGui.Button("Cancel"))
                    confirming = null;
            }
        }
    }

    /// <summary>r6 (sections 3, 4 and 7): the setting, the status line, a STOP and its way out, decompression and the check.</summary>
    private void DrawCompression(PluginConnection connection)
    {
        var storage = connection.Storage;
        ImGui.TextUnformatted(CompressionTitle);
        // Owner request (2026-11-26): the explanation is a word-wrapped tooltip on a small info marker beside the title.
        HumanLookControls.Info(CompressionNote);
        var compressNew = connection.Configuration.CompressNewFiles;
        if (ImGui.Checkbox("Compress RSC files##storage-compress-new", ref compressNew))
        {
            connection.SetCompressNewFiles(compressNew);
            compressionMessage = compressNew
                ? "Saved: new files are compressed from now on, and existing files in RSC's folders when RSC is idle."
                : "Saved: new files are no longer compressed. Nothing was decompressed.";
        }
        if (storage.NeedsUpgradeConfirmation(connection.Configuration.CompressNewFiles))
        {
            ImGui.TextColored(Waiting, UpgradeNotice);
            if (ImGui.Button("Compress existing files"))
                compressionMessage = storage.ConfirmExistingFiles() ?? "Existing files are compressed in the background when RSC is idle.";
        }
        foreach (var note in storage.FolderNotes)
            ImGui.TextDisabled(note);
        if (storage.WorkText is { } status)
            ImGui.TextColored(Waiting, status);
        var state = storage.WorkState;
        if (state?.LastResult is { } result)
        {
            ImGui.TextDisabled(result.Text);
            if (result.Files != 0)
                ImGui.TextDisabled($"{result.Files} file(s): {AppearanceCaptureText.Size(result.LogicalBytes)}, on disk: {AppearanceCaptureText.Size(result.OnDiskBytes)}.");
        }
        if (state?.LastCheck is { } check)
            ImGui.TextDisabled("Last check: " + check.Text);
        if (state?.Stop is { } stop)
            DrawStop(connection, stop);
        if (storage.Ready && state is not null)
        {
            if (state.CheckRequested)
                ImGui.TextDisabled("A check of stored files is waiting for an idle moment.");
            else if (ImGui.Button("Check stored files"))
                compressionMessage = storage.RequestCheck() ?? "Stored files are checked when RSC is idle.";
            if (state.Wanted == StorageWorkMode.Decompress)
            {
                ImGui.SameLine();
                if (ImGui.Button("Stop decompression"))
                    compressionMessage = storage.StopDecompression() ?? "Decompression stops between files.";
            }
            else if (state.Stop is null)
            {
                ImGui.TextDisabled(DecompressScope);
                if (confirming != "decompress")
                {
                    if (ImGui.Button("Decompress stored files"))
                        confirming = "decompress";
                }
                else
                {
                    if (ImGui.Button("Confirm decompression"))
                    {
                        confirming = null;
                        compressionMessage = connection.DecompressStoredFiles() ??
                            "\"Compress RSC files\" was turned off; stored files are decompressed when RSC is idle.";
                    }
                    ImGui.SameLine();
                    if (ImGui.Button("Cancel##decompress"))
                        confirming = null;
                }
            }
        }
        if (compressionMessage is { } said)
            ImGui.TextColored(Waiting, said);
    }

    /// <summary>
    /// r6 (4.7, D-E): the STOP, what it names, and its way out. A hash STOP is
    /// cleared by a check that finds every file matching; an interrupt STOP
    /// only by "Remove these saved looks" or the owner's reset, each confirmed.
    /// </summary>
    private void DrawStop(PluginConnection connection, StorageStopMarker stop)
    {
        var storage = connection.Storage;
        ImGui.TextColored(Waiting, stop.Text);
        if (stop.SavedLooks.Count != 0)
            ImGui.TextDisabled("Saved looks that use this file: " + string.Join(", ", stop.SavedLooks.Select(label => "\"" + label + "\"")) + ".");
        if (stop.InCache)
            ImGui.TextDisabled("The download cache also holds this file; the cache removes a file it proves damaged and downloads it again.");
        if (stop.SavedLooks.Count != 0)
        {
            if (confirming != "remove-looks")
            {
                if (ImGui.Button("Remove these saved looks"))
                    confirming = "remove-looks";
            }
            else
            {
                ImGui.TextDisabled("Removes these saved looks from this PC through the saved looks' own removal; files another saved look uses are kept. " +
                    "Published copies and placed actors are not changed.");
                if (ImGui.Button("Confirm removal##looks"))
                {
                    confirming = null;
                    connection.RemoveStopLooks();
                    compressionMessage = "Removing the saved looks; the result is in the plugin log, and the stop goes once the file is gone.";
                }
                ImGui.SameLine();
                if (ImGui.Button("Cancel##looks"))
                    confirming = null;
            }
        }
        if (stop.Kind == StorageStopKind.Interrupt)
        {
            if (confirming != "reset")
            {
                ImGui.SameLine();
                if (ImGui.Button("Reset this stop"))
                    confirming = "reset";
            }
            else
            {
                ImGui.TextDisabled("A reset lets the work try this file again; if it interrupts the work three more times, it stops again.");
                if (ImGui.Button("Confirm reset"))
                {
                    confirming = null;
                    compressionMessage = storage.ResetInterrupt() ?? "The stop was reset.";
                }
                ImGui.SameLine();
                if (ImGui.Button("Cancel##reset"))
                    confirming = null;
            }
        }
    }

    /// <summary>r6 (5.1): the old download caches and "Clear old downloads", carried out at the next load.</summary>
    private void DrawOldDownloads(StorageLocationRun storage)
    {
        if (!storage.Ready)
            return;
        var old = storage.OldDownloads().Where(entry => entry.Bytes is > 0).ToList();
        var pending = storage.ClearDownloadsPending;
        if (old.Count == 0 && pending is null)
            return;
        ImGui.TextUnformatted("Old downloads");
        if (pending is not null)
        {
            ImGui.TextUnformatted("At the next load: clear the old downloads at " + (pending.Root ?? OlderDefault) + ".");
            if (ImGui.Button("Withdraw##clear-downloads"))
                locationMessage = storage.WithdrawClearDownloads() ? "The request was withdrawn." : "The request could not be withdrawn.";
        }
        foreach (var (location, bytes) in old)
        {
            using var row = ImRaii.PushId("old-" + location.CatalogueId + (location.Root ?? "-"));
            ImGui.TextUnformatted($"  {location.Root ?? OlderDefault}: {AppearanceCaptureText.Size(bytes ?? 0)}");
            if (location.Root is null)
                ImGui.Checkbox("No RSyncStageCraft build older than S1 is installed##older", ref noOlderBuild);
            ImGui.SameLine();
            var key = "clear-" + location.CatalogueId + (location.Root ?? "-");
            if (confirming != key)
            {
                if (ImGui.Button("Clear old downloads"))
                    confirming = key;
            }
            else
            {
                if (ImGui.Button("Confirm clearing"))
                {
                    confirming = null;
                    locationMessage = storage.RequestClearDownloads(location, location.Root is null && noOlderBuild) ??
                        "Recorded: the old downloads are cleared when the plugin next loads.";
                }
                ImGui.SameLine();
                if (ImGui.Button("Cancel##clear"))
                    confirming = null;
            }
        }
    }

    /// <summary>Opens the folder in the system's file browser. Nothing in it is read or changed.</summary>
    private void OpenFolder(string label, string path)
    {
        if (!ImGui.Button(label))
            return;
        if (!Directory.Exists(path))
        {
            message = "That folder does not exist yet: it is created when something is first stored there.";
            return;
        }
        try
        {
            using var opened = Process.Start(new ProcessStartInfo { FileName = path, UseShellExecute = true });
            message = null;
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            // The type only: an exception message may name a path.
            message = $"The folder could not be opened ({exception.GetType().Name}).";
        }
    }
}
