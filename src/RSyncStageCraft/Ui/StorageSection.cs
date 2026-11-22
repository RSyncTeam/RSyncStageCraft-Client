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
/// S1: a location for both can be chosen here, as a pending choice only
/// (<see cref="StorageLocationRun.Choose"/>); the move itself runs at the next
/// load, never from this section. Nothing here copies, compresses, cleans or
/// deletes anything.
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

    internal const string LocationTitle = "Location of saved looks and downloads";
    internal const string MoveNote =
        "A move runs when the plugin next loads: saved looks are copied, verified, then switched over, and the old folder is kept, " +
        "marked as moved, and never used again. Appearances are unavailable during that load; reload once more when it has finished. " +
        "Downloads are not copied: the new location's download cache starts empty and others' looks are downloaded again as needed; " +
        "the old download cache is left as it is.";
    internal const string DowngradeNote =
        "After a move, do not go back to an older RSyncStageCraft build: it does not know about the new location and would open the old, moved-away folder.";

    private string? message;
    private string? locationMessage;
    private string folderDraft = string.Empty;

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
        DrawLocation(connection.Storage);
        ImGui.PopTextWrapPos();
    }

    /// <summary>S1: the location in use, what this load did, and the pending choice. Choosing only records it for the next load.</summary>
    private void DrawLocation(StorageLocationRun storage)
    {
        ImGui.TextUnformatted(LocationTitle);
        var startup = storage.Startup;
        ImGui.TextDisabled(startup.Kind == StorageStartupKind.Unavailable
            ? "In use: unavailable for this load."
            : "In use: " + (startup.ActiveRoot ?? "the default location (this plugin's settings folder)"));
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
        var (hasPending, pendingRoot) = storage.Pending;
        if (hasPending)
            ImGui.TextUnformatted("At the next load: " + (pendingRoot is null ? "return to the default location." : "move to " + pendingRoot + "."));

        if (storage.Ready)
        {
            ImGui.InputText("Folder##storage-root", ref folderDraft, StorageDestination.MaximumRootLength);
            if (ImGui.Button("Move here at next load"))
                locationMessage = storage.Choose(folderDraft) ?? "Recorded: the move runs when the plugin next loads.";
            if (startup.ActiveRoot is not null)
            {
                ImGui.SameLine();
                if (ImGui.Button("Return to the default at next load"))
                    locationMessage = storage.Choose(null) ?? "Recorded: saved looks return to the default location when the plugin next loads.";
            }
            if (hasPending)
            {
                ImGui.SameLine();
                if (ImGui.Button("Cancel the pending move"))
                    locationMessage = storage.Withdraw() ? "The pending move was cancelled." : "The pending move could not be cancelled.";
            }
        }
        if (locationMessage is { } said)
            ImGui.TextColored(Waiting, said);
        ImGui.TextDisabled(MoveNote);
        ImGui.TextDisabled(DowngradeNote);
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
