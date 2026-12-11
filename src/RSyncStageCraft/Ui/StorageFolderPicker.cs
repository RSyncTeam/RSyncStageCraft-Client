using System.Numerics;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface.Utility;
using Dalamud.Interface.Utility.Raii;
using RSyncStageCraft.Core.Storage;

namespace RSyncStageCraft.Ui;

/// <summary>Storage UI r2: the folder reads the picker makes (a seam, so the picker is tested without a file system).</summary>
internal interface IStorageFolderSource
{
    /// <summary>Whether the folder exists.</summary>
    bool Exists(string path);

    /// <summary>This PC's ready fixed drives, as root folders. May throw.</summary>
    IReadOnlyList<string> Drives();

    /// <summary>The folder's subfolders (full paths, sorted), at most <paramref name="maximum"/>. May throw.</summary>
    IReadOnlyList<string> Folders(string path, int maximum, out bool truncated);
}

/// <summary>What the owner did in one frame of the picker's window; applied after the window has ended.</summary>
internal enum StoragePickerActionKind
{
    None,
    /// <summary>Open the folder (a double click).</summary>
    Enter,
    /// <summary>Select the folder (a single click).</summary>
    Select,
    /// <summary>Up to the parent folder, or to the drives from a drive.</summary>
    Up,
    /// <summary>The list of drives.</summary>
    Drives,
    /// <summary>Read the shown folder again.</summary>
    Refresh,
    /// <summary>"Use this folder": the selected folder, or else the shown one.</summary>
    Choose,
    /// <summary>"Cancel" or the window's close button.</summary>
    Cancel,
}

internal readonly record struct StoragePickerAction(StoragePickerActionKind Kind, string? Path = null);

/// <summary>
/// Storage UI r2 (Codex's review of r1, finding 1): RSC's own "Choose
/// Storage Directory" picker, replacing Dalamud's FileDialog, which reads
/// folders inside its own ImGui window and child scopes so that a failed read
/// leaves them unbalanced.
/// <para>
/// Reads and scopes are kept apart. Every folder read (the start folder, a
/// folder entered, Up, the drives, Refresh) happens in this class, in the
/// plugin's draw, before the picker's window begins or after it has ended:
/// never inside an ImGui scope. Opening only records the request; the first
/// read happens at the picker's next draw. The window
/// (<see cref="StorageFolderPickerView"/>) draws the cached listing only: it
/// makes no file system call and returns what the owner did, which is applied
/// after its End. Every scope it opens is closed by a finally or a disposed
/// scope, so even an unexpected exception leaves the ImGui stack balanced; it
/// is then caught, the picker is closed, and one visible line says so. No
/// ImGui recovery call is made or needed.
/// </para>
/// <para>
/// A folder that cannot be read (inaccessible, deleted meanwhile, not ready)
/// is a visible line in the window; the listing shown before stays. A start
/// folder that cannot be read falls back to the next, then to the drives.
/// </para>
/// <para>
/// Lifetime. Each open has a new generation; a chosen folder only fills the
/// draft, and is taken once, only by the generation that opened it, in the
/// next frame its section is drawn. In any frame the section was not drawn
/// (another tab, the Storage header collapsed, the main window closed or
/// collapsed), the picker is closed and a result not taken yet is dropped
/// (Codex's review of r1, finding 2). It also closes when another open
/// replaces it, and on unload. While it is open, every left press is claimed
/// from the gizmos (<see cref="ClaimsPress"/>).
/// </para>
/// </summary>
internal sealed class StorageFolderPicker : IDisposable
{
    internal const string Title = "Choose Storage Directory";
    /// <summary>The most subfolders listed at once (a folder with more says so).</summary>
    internal const int MaximumFolders = 1000;
    internal const string DrawFailed =
        "The folder picker stopped ({0}) and was closed; Root directory was not changed. Type or paste the folder instead, or open the picker again.";
    internal const string ReadFailed = "That folder could not be read ({0}); choose another.";
    internal const string DrivesFailed = "The drives could not be listed ({0}). Type or paste the folder in Root directory instead.";

    private readonly IStorageFolderSource source;
    private readonly Func<StorageFolderPicker, StoragePickerAction> view;
    private bool open;
    private bool starting;
    private string? startDraft;
    private bool shownThisFrame;
    private int generation;
    private (int Generation, string Folder)? result;
    private bool disposed;
    private IReadOnlyList<string> entries = [];

    /// <param name="source">The folder reads (made only by this class, outside any ImGui scope).</param>
    /// <param name="view">Draws the window from this picker's state and returns what the owner did (no file system call).</param>
    internal StorageFolderPicker(IStorageFolderSource source, Func<StorageFolderPicker, StoragePickerAction> view)
    {
        this.source = source ?? throw new ArgumentNullException(nameof(source));
        this.view = view ?? throw new ArgumentNullException(nameof(view));
    }

    /// <summary>The picker on the real file system and its ImGui window.</summary>
    internal static StorageFolderPicker ForThisPc() => new(new StorageFolderSource(), StorageFolderPickerView.Draw);

    internal bool IsOpen => open;

    /// <summary>The generation of the last open (0 before any).</summary>
    internal int Generation => generation;

    /// <summary>The last failure that closed the picker, as one line for the section; cleared by the next open.</summary>
    internal string? Error { get; private set; }

    /// <summary>The folder shown; null for the list of drives.</summary>
    internal string? Current { get; private set; }

    /// <summary>The cached listing of <see cref="Current"/> (or the drives).</summary>
    internal IReadOnlyList<string> Entries => entries;

    /// <summary>The folder had more subfolders than <see cref="MaximumFolders"/>.</summary>
    internal bool Truncated { get; private set; }

    /// <summary>The folder selected in the listing, if any.</summary>
    internal string? Selected { get; private set; }

    /// <summary>Why the last read failed, shown in the window; cleared by the next read that succeeds.</summary>
    internal string? ListError { get; private set; }

    /// <summary>The folder "Use this folder" would choose.</summary>
    internal string? Target => Selected ?? Current;

    /// <summary>Whether this frame's left press is claimed from the gizmos: always while the picker is open.</summary>
    internal static bool ClaimsPress(bool pickerOpen, bool pressed) => pickerOpen && pressed;

    /// <summary>
    /// On the owner's click: records an open at <paramref name="draft"/>.
    /// Nothing is read here (the first read is at the next draw). Returns the
    /// new generation, or 0 after unload.
    /// </summary>
    internal int Open(string? draft)
    {
        Close();
        Error = null;
        if (disposed)
            return 0;
        open = true;
        starting = true;
        startDraft = draft;
        shownThisFrame = true;
        return ++generation;
    }

    /// <summary>The section that opened the picker was drawn this frame; without it the picker closes at its next draw.</summary>
    internal void KeepOpen()
    {
        if (open)
            shownThisFrame = true;
    }

    /// <summary>
    /// The plugin's draw, after every window and outside every ImGui scope:
    /// closes the picker (dropping a result not taken) when its section was
    /// not drawn this frame; otherwise makes the pending reads, draws the
    /// window once, and applies what the owner did after the window has ended.
    /// </summary>
    internal void Draw()
    {
        var present = shownThisFrame;
        shownThisFrame = false;
        if (!present)
        {
            Close();
            return;
        }
        if (!open)
            return;
        if (starting)
        {
            starting = false;
            Start(startDraft);
        }
        StoragePickerAction action;
        try
        {
            action = view(this);
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            // The window's scopes were closed by its own finally blocks; only the picker is dropped.
            Close();
            Error = string.Format(System.Globalization.CultureInfo.InvariantCulture, DrawFailed, exception.GetType().Name);
            return;
        }
        Apply(action);
    }

    /// <summary>The folder chosen in the open of <paramref name="openedAs"/>, once; false for any other generation.</summary>
    internal bool TryTake(int openedAs, out string folder)
    {
        folder = string.Empty;
        if (openedAs == 0 || result is not { } taken || taken.Generation != openedAs)
            return false;
        result = null;
        folder = taken.Folder;
        return true;
    }

    /// <summary>Closes the picker and drops any result not taken yet.</summary>
    internal void Close()
    {
        result = null;
        shownThisFrame = false;
        EndOpen();
    }

    public void Dispose()
    {
        disposed = true;
        Close();
    }

    internal const string ShowingNext = "Showing the next folder instead.";
    internal const string ShowingDrives = "Showing the drives instead.";

    /// <summary>
    /// The first read: the draft's nearest existing folder, then the
    /// default's drive, then the drives. Review of 2f7f079, finding 2: the
    /// first start that could not be read stays a visible line after the
    /// fallback.
    /// </summary>
    private void Start(string? draft)
    {
        string? failed = null;
        IReadOnlyList<string> starts;
        try
        {
            starts = StartFolders(draft, source.Exists).ToArray();
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            starts = [];
            failed = Format(ReadFailed, exception);
        }
        foreach (var start in starts)
        {
            if (Navigate(start))
            {
                if (failed is not null)
                    ListError = failed + " " + ShowingNext;
                return;
            }
            failed ??= ListError;
        }
        if (ShowDrives())
        {
            if (failed is not null)
                ListError = failed + " " + ShowingDrives;
        }
        else if (failed is not null)
        {
            ListError = failed + " " + ListError;
        }
    }

    /// <summary>After the window has ended: what the owner did (reads happen here, outside every ImGui scope).</summary>
    private void Apply(StoragePickerAction action)
    {
        switch (action.Kind)
        {
            case StoragePickerActionKind.Enter when action.Path is { } path:
                Navigate(path);
                break;
            case StoragePickerActionKind.Select when action.Path is { } path:
                Selected = string.Equals(Selected, path, StringComparison.OrdinalIgnoreCase) ? null : path;
                break;
            case StoragePickerActionKind.Up:
                if (Current is { } shown && Path.GetDirectoryName(shown) is { Length: > 0 } parent)
                    Navigate(parent);
                else
                    ShowDrives();
                break;
            case StoragePickerActionKind.Drives:
                ShowDrives();
                break;
            case StoragePickerActionKind.Refresh:
                if (Current is { } again)
                    Navigate(again);
                else
                    ShowDrives();
                break;
            case StoragePickerActionKind.Choose:
                if (Target is not { } chosen)
                {
                    ListError = "Select a drive or a folder first.";
                    break;
                }
                var opened = generation;
                EndOpen();
                result = (opened, chosen);
                break;
            case StoragePickerActionKind.Cancel:
                Close();
                break;
        }
    }

    /// <summary>Reads a folder; on success it is shown, otherwise the listing stays and the window says why.</summary>
    private bool Navigate(string path)
    {
        try
        {
            if (!source.Exists(path))
                throw new DirectoryNotFoundException();
            var listed = source.Folders(path, MaximumFolders, out var truncated);
            Current = path;
            entries = listed;
            Truncated = truncated;
            Selected = null;
            ListError = null;
            return true;
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            // The type only: an exception message may name a path.
            ListError = Format(ReadFailed, exception);
            return false;
        }
    }

    private bool ShowDrives()
    {
        try
        {
            var drives = source.Drives();
            Current = null;
            entries = drives;
            Truncated = false;
            Selected = null;
            ListError = null;
            return true;
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            ListError = Format(DrivesFailed, exception);
            return false;
        }
    }

    private void EndOpen()
    {
        open = false;
        starting = false;
        startDraft = null;
        Current = null;
        entries = [];
        Truncated = false;
        Selected = null;
        ListError = null;
    }

    private static string Format(string text, Exception exception) =>
        string.Format(System.Globalization.CultureInfo.InvariantCulture, text, exception.GetType().Name);

    /// <summary>
    /// The start folders, best first: the draft's nearest existing folder
    /// (when the draft is a valid local path), then the configured default's
    /// drive. Read when the picker first draws, never inside an ImGui scope.
    /// </summary>
    internal static IEnumerable<string> StartFolders(string? draft, Func<string, bool> exists)
    {
        if (StorageDestination.Normalize(draft, out _) is { } full)
        {
            for (var folder = full; !string.IsNullOrEmpty(folder); folder = Path.GetDirectoryName(folder))
            {
                if (exists(folder))
                {
                    yield return folder;
                    break;
                }
            }
        }
        if (Path.GetPathRoot(StorageLayout.NewInstallationRoot) is { Length: > 0 } drive)
            yield return drive;
    }
}

/// <summary>Storage UI r2: the real folder reads (hidden, system and link folders are not listed).</summary>
internal sealed class StorageFolderSource : IStorageFolderSource
{
    /// <summary>
    /// The listing options. Review of 2f7f079, finding 1: inaccessible
    /// folders are not ignored, so a folder that cannot be listed throws (and
    /// is shown as an error) instead of looking empty; the listing is not
    /// recursive, so this applies to the folder itself only.
    /// </summary>
    internal static readonly EnumerationOptions Listing = new()
    {
        RecurseSubdirectories = false,
        IgnoreInaccessible = false,
        ReturnSpecialDirectories = false,
        AttributesToSkip = FileAttributes.Hidden | FileAttributes.System | FileAttributes.ReparsePoint,
    };

    public bool Exists(string path) => Directory.Exists(path);

    public IReadOnlyList<string> Drives() =>
        DriveInfo.GetDrives().Where(drive => drive.DriveType == DriveType.Fixed && drive.IsReady)
            .Select(drive => drive.RootDirectory.FullName).ToArray();

    public IReadOnlyList<string> Folders(string path, int maximum, out bool truncated)
    {
        var listed = Directory.EnumerateDirectories(path, "*", Listing).Take(maximum + 1).ToList();
        truncated = listed.Count > maximum;
        return listed.Take(maximum).Order(StringComparer.OrdinalIgnoreCase).ToArray();
    }
}

/// <summary>
/// Storage UI r2: the picker's window. It draws the picker's cached state
/// only (no file system call) and returns what the owner did. Its window is
/// ended in a finally block and its child and other scopes are disposed
/// scopes, so every scope it opens is closed whatever happens inside.
/// </summary>
internal static class StorageFolderPickerView
{
    internal static StoragePickerAction Draw(StorageFolderPicker picker)
    {
        var action = default(StoragePickerAction);
        var keepOpen = true;
        ImGui.SetNextWindowSize(new Vector2(560, 420) * ImGuiHelpers.GlobalScale, ImGuiCond.FirstUseEver);
        var visible = ImGui.Begin(StorageFolderPicker.Title + "###rsc-storage-folder", ref keepOpen, ImGuiWindowFlags.NoCollapse);
        try
        {
            if (visible)
                action = Content(picker);
        }
        finally
        {
            ImGui.End();
        }
        return keepOpen ? action : new(StoragePickerActionKind.Cancel);
    }

    private static StoragePickerAction Content(StorageFolderPicker picker)
    {
        var action = default(StoragePickerAction);
        using var id = ImRaii.PushId("rsc-storage-folder");
        using (ImRaii.Disabled(picker.Current is null))
        {
            if (ImGui.Button("Up"))
                action = new(StoragePickerActionKind.Up);
        }
        ImGui.SameLine();
        if (ImGui.Button("Drives"))
            action = new(StoragePickerActionKind.Drives);
        ImGui.SameLine();
        if (ImGui.Button("Refresh"))
            action = new(StoragePickerActionKind.Refresh);
        ImGui.SameLine();
        ImGui.TextUnformatted(picker.Current ?? "Drives on this PC");
        if (picker.ListError is { } failed)
            ImGui.TextColored(new Vector4(0.95f, 0.8f, 0.35f, 1f), failed);

        var footer = ImGui.GetFrameHeightWithSpacing() * 2.5f;
        using (var list = ImRaii.Child("##folders", new Vector2(-1, -footer), true))
        {
            if (list.Success)
            {
                if (picker.Entries.Count == 0)
                    ImGui.TextDisabled(picker.Current is null ? "No drives are listed." : "No folders here.");
                for (var index = 0; index < picker.Entries.Count; index++)
                {
                    var entry = picker.Entries[index];
                    var name = picker.Current is null ? entry : Path.GetFileName(entry);
                    var selected = string.Equals(picker.Selected, entry, StringComparison.OrdinalIgnoreCase);
                    if (ImGui.Selectable(name + "##folder-" + index, selected, ImGuiSelectableFlags.AllowDoubleClick))
                        action = new(ImGui.IsMouseDoubleClicked(ImGuiMouseButton.Left) ? StoragePickerActionKind.Enter : StoragePickerActionKind.Select, entry);
                }
                if (picker.Truncated)
                    ImGui.TextDisabled($"Only the first {StorageFolderPicker.MaximumFolders} folders are shown; type or paste the path instead.");
            }
        }

        ImGui.TextUnformatted("Folder: " + (picker.Target ?? "none selected"));
        using (ImRaii.Disabled(picker.Target is null))
        {
            if (ImGui.Button("Use this folder"))
                action = new(StoragePickerActionKind.Choose);
        }
        // Review of 2f7f079, finding 3: a disposed tooltip scope, like every other scope in this window.
        if (ImGui.IsItemHovered(ImGuiHoveredFlags.AllowWhenDisabled))
        {
            using var tip = ImRaii.Tooltip();
            ImGui.TextUnformatted("Fills Root directory only; press Use folder there to check, scan and apply it.");
        }
        ImGui.SameLine();
        if (ImGui.Button("Cancel"))
            action = new(StoragePickerActionKind.Cancel);
        return action;
    }
}
