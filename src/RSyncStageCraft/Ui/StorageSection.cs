using System.Diagnostics;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface.Utility.Raii;
using RSyncStageCraft.Core.Appearance;

namespace RSyncStageCraft.Ui;

/// <summary>
/// T-1: Settings, Storage. This PC's two stores, each with its location, its
/// use and limit, and Open folder: the saved looks (the human looks' local
/// store; its use is from the last Load saved looks, so nothing is read from
/// disk here) and the download cache (its in-memory use). The connected
/// server's quota is not shown here; Appearances shows it as server storage.
/// Nothing here moves, compresses, cleans or deletes anything, and no
/// location can be chosen; those are a separate design.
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

    private string? message;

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
        ImGui.PopTextWrapPos();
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
