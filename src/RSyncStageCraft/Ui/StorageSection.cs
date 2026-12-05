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
/// r6 (design section 7): the data root line, the locations used with "Use
/// this data root" (recorded for the next reload, D-C, with "Reload now"),
/// "Copy my saved looks here" (S1's move, at the next load), the root offers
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
        "\"Use this data root\" points saved looks and downloads at that folder from the next reload. Nothing is copied or marked, " +
        "and the old data root stays usable. Its download cache (up to 10 GiB) stays on disk until you clear it below. " +
        "Configuration and credentials stay in the plugin's settings folder.";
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

    internal void Draw(PluginConnection connection)
    {
        using var id = ImRaii.PushId("storage");
        ImGui.PushTextWrapPos(0f);
        ImGui.TextDisabled(ServerNote);

        ImGui.Spacing();
        ImGui.TextUnformatted(SavedLooksTitle);
        if (connection.HumanAppearanceDebug is { } run)
        {
            ImGui.TextDisabled("Location: " + run.CatalogueRoot);
            var usage = run.Debug.Snapshot().Usage;
            if (usage is { } used)
                ImGui.TextUnformatted($"Use: {AppearanceCaptureText.Size(used.UsedBytes)} of {AppearanceCaptureText.Size(used.LimitBytes)} (at the last Load saved looks)");
            else
                ImGui.TextDisabled(NotListed);
            OpenFolder("Open folder##saved-looks", run.CatalogueRoot);
        }
        else
        {
            ImGui.TextDisabled("Saved looks are unavailable on this client.");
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

    /// <summary>r6: the data root, what this load did, the root offers, the locations used, and the pending redirect or copy.</summary>
    private void DrawLocation(PluginConnection connection)
    {
        var storage = connection.Storage;
        ImGui.TextUnformatted(LocationTitle);
        var startup = storage.Startup;
        ImGui.TextDisabled(startup.Kind == StorageStartupKind.Unavailable
            ? "Data root: unavailable for this load."
            : "Data root: " + (startup.ActiveRoot ?? OlderDefault));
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
        DrawRootIssue(storage, startup.RootIssue);
        DrawSetupFolders(storage);

        var (hasRedirect, redirectRoot) = storage.Redirect;
        if (hasRedirect)
        {
            ImGui.TextUnformatted("At the next reload: use " + (redirectRoot ?? OlderDefault) + ".");
            if (ImGui.Button("Reload now##storage-reload"))
                locationMessage = connection.OpenReload()
                    ? "Dalamud's plugin list is open at this plugin: turn it off and on there to reload (or restart the game)."
                    : "The plugin list could not be opened; reload the plugin from Dalamud's plugin list, or restart the game.";
            ImGui.SameLine();
            if (ImGui.Button("Withdraw##storage-redirect"))
                locationMessage = storage.WithdrawRoot() ? "The data root change was withdrawn." : "The data root change could not be withdrawn.";
        }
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
            // Design section 2.4: the load could not use its data root, so "Choose a data root" is offered here. Only recorded now;
            // the next reload runs every check of 2.1 and 2.2 at the chosen root (a root that is not this installation's is offered
            // for the take-over then). Nothing is created, copied or deleted now.
            ImGui.TextDisabled("Choose a data root:");
            ImGui.InputText("Folder##storage-recover-root", ref folderDraft, StorageDestination.MaximumRootLength);
            if (ImGui.Button("Use this data root##storage-recover-use"))
                locationMessage = storage.ChooseRoot(folderDraft) ?? "Recorded: this data root is used from the next reload. Nothing was created or copied.";
            if (startup.RootIssue?.Offer != StorageRootOffer.TryAgain && storage.FirstLoadChoice is null && startup.ActiveRoot is null &&
                storage.KnownLocations().Any(location => location.Root is null))
            {
                if (ImGui.Button("Use the " + OlderDefault + "##storage-recover-older"))
                    locationMessage = storage.ChooseRoot(null) ?? "Recorded: the settings folder is used from the next reload.";
            }
        }
        if (storage.Ready)
        {
            var known = storage.KnownLocations().Where(location => !StorageLayout.SameRoot(location.Root, startup.ActiveRoot)).ToList();
            if (known.Count != 0 || startup.ActiveRoot is not null)
                ImGui.TextDisabled("Locations used before:");
            foreach (var location in known)
            {
                using var row = ImRaii.PushId("location-" + location.CatalogueId + (location.Root ?? "-"));
                ImGui.TextUnformatted("  " + (location.Root ?? OlderDefault) + (location.LastUsedUtcTicks > 0
                    ? $" (last used {new DateTime(location.LastUsedUtcTicks, DateTimeKind.Utc).ToLocalTime():yyyy-MM-dd})"
                    : string.Empty));
                ImGui.SameLine();
                if (ImGui.Button("Use this data root"))
                    locationMessage = storage.ChooseRoot(location.Root) ?? "Recorded: this data root is used from the next reload.";
            }
            if (startup.ActiveRoot is not null && known.All(location => location.Root is not null))
            {
                if (ImGui.Button("Use the " + OlderDefault))
                    locationMessage = storage.ChooseRoot(null) ?? "Recorded: the settings folder is used from the next reload.";
            }
            ImGui.InputText("Folder##storage-root", ref folderDraft, StorageDestination.MaximumRootLength);
            if (ImGui.Button("Use this data root##storage-new-root"))
                locationMessage = storage.ChooseRoot(folderDraft) ?? "Recorded: this data root is used from the next reload. Nothing was copied.";
            ImGui.SameLine();
            if (ImGui.Button("Copy my saved looks here"))
                locationMessage = storage.Choose(folderDraft) ?? "Recorded: saved looks are copied there when the plugin next loads.";
        }
        if (locationMessage is { } said)
            ImGui.TextColored(Waiting, said);
        ImGui.TextDisabled(RedirectNote);
        ImGui.TextDisabled(CopyNote);
        ImGui.TextDisabled(DowngradeNote);
    }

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
            ImGui.TextDisabled("Or choose a data root below; it is used from the next reload.");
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
