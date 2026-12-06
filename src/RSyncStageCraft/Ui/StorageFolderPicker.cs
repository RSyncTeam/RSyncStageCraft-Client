using Dalamud.Interface.ImGuiFileDialog;
using RSyncStageCraft.Core.Storage;

namespace RSyncStageCraft.Ui;

/// <summary>Storage UI r1: one open folder dialog, as the picker sees it (a seam, so the picker is tested without ImGui).</summary>
internal interface IStorageFolderDialog
{
    /// <summary>Draws one frame; true when the dialog ended this frame (a folder chosen, Cancel or its close button).</summary>
    bool Draw();

    /// <summary>The chosen folder, read in the frame <see cref="Draw"/> returned true; null after Cancel or a close.</summary>
    string? Chosen();

    /// <summary>Hides the dialog. No ImGui call and no file system call.</summary>
    void Hide();
}

/// <summary>
/// Storage UI r1 (Codex's transition brief): the "Choose Storage Directory"
/// picker of Settings, Storage. It only fills the root directory draft: a
/// chosen folder is handed to the section that opened it, which applies it
/// only through "Use folder" and the full check, scan and switch. Cancel or a
/// close leaves the draft as it was.
/// <para>
/// Error boundary. Opening (the start folder's checks, then the dialog's
/// constructor, which lists the start folder) runs on the click, outside any
/// ImGui window, and is caught whole: a failure opens nothing and leaves one
/// visible line. The dialog is drawn by the plugin's draw as its last step,
/// outside every RSC window; an exception from its draw is caught, the dialog
/// is discarded (never drawn again) and one visible line says so, so
/// Dalamud does not disable the plugin's whole interface. Limitation, reported
/// to Codex (Dalamud 15.0.3.7, c9dacb09): such an exception is thrown inside
/// the dialog's own ImGui window, child and icon-font scopes, and neither
/// that build nor its ImGui bindings offer a verified stack-safe recovery, so
/// the ImGui stack is not guaranteed to be balanced after it. No manual
/// End or Pop sequence is guessed here. The throw surface is reduced instead:
/// the create-folder button (an unguarded folder creation inside the window)
/// is disabled, and RSC adds no sidebar entry.
/// </para>
/// <para>
/// Lifetime. Each open has a new generation; a result is taken only by the
/// generation that opened it, once. The dialog is closed, with no result, when
/// the section was not drawn in the frame (another tab, the Storage header
/// collapsed, or the main window closed or collapsed), when another open
/// replaces it, and on unload. While it is open, every left press is claimed
/// from the gizmos (<see cref="ClaimsPress"/>).
/// </para>
/// </summary>
internal sealed class StorageFolderPicker : IDisposable
{
    internal const string Title = "Choose Storage Directory";
    internal const string OpenFailed = "The folder picker could not open ({0}). Type or paste the folder in Root directory instead.";
    internal const string DrawFailed =
        "The folder picker stopped ({0}) and was closed; Root directory was not changed. Type or paste the folder instead, or open the picker again.";

    private readonly Func<string?, IEnumerable<string>> startFolders;
    private readonly Func<string, IStorageFolderDialog> create;
    private IStorageFolderDialog? dialog;
    private bool shownThisFrame;
    private int generation;
    private (int Generation, string Folder)? result;
    private bool disposed;

    /// <param name="startFolders">The folders to start in, best first (file system checks, run only when opening).</param>
    /// <param name="create">Creates and shows the dialog at a start folder; it may throw (the start folder is listed).</param>
    internal StorageFolderPicker(Func<string?, IEnumerable<string>> startFolders, Func<string, IStorageFolderDialog> create)
    {
        this.startFolders = startFolders ?? throw new ArgumentNullException(nameof(startFolders));
        this.create = create ?? throw new ArgumentNullException(nameof(create));
    }

    /// <summary>The picker on Dalamud's own folder dialog, starting at the draft's nearest existing folder.</summary>
    internal static StorageFolderPicker Dalamud() => new(StartFolders, start => new DalamudStorageFolderDialog(start));

    internal bool IsOpen => dialog is not null;

    /// <summary>The generation of the last open (0 before any).</summary>
    internal int Generation => generation;

    /// <summary>The last open or draw failure, as one line; cleared by the next open.</summary>
    internal string? Error { get; private set; }

    /// <summary>Whether this frame's left press is claimed from the gizmos: always while the picker is open.</summary>
    internal static bool ClaimsPress(bool pickerOpen, bool pressed) => pickerOpen && pressed;

    /// <summary>
    /// On the owner's click: opens the picker at the first start folder that
    /// opens. Returns the new generation, or 0 with <see cref="Error"/> when
    /// none opened (nothing is open then).
    /// </summary>
    internal int Open(string? draft)
    {
        Close();
        Error = null;
        if (disposed)
            return 0;
        Exception? last = null;
        try
        {
            foreach (var start in startFolders(draft))
            {
                try
                {
                    dialog = create(start);
                    break;
                }
                catch (Exception exception) when (exception is not OutOfMemoryException)
                {
                    last = exception;
                }
            }
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            last = exception;
        }
        if (dialog is null)
        {
            // The type only: an exception message may name a path.
            Error = string.Format(System.Globalization.CultureInfo.InvariantCulture, OpenFailed, last?.GetType().Name ?? "no start folder");
            return 0;
        }
        generation++;
        shownThisFrame = true;
        return generation;
    }

    /// <summary>The section that opened the picker was drawn this frame; without it the picker closes before its next draw.</summary>
    internal void KeepOpen()
    {
        if (dialog is not null)
            shownThisFrame = true;
    }

    /// <summary>
    /// The plugin's draw, after every window: draws the open dialog once, or
    /// closes it when its section was not drawn this frame.
    /// </summary>
    internal void Draw()
    {
        if (dialog is not { } open)
            return;
        if (!shownThisFrame)
        {
            Close();
            return;
        }
        shownThisFrame = false;
        bool ended;
        string? chosen;
        try
        {
            ended = open.Draw();
            chosen = ended ? open.Chosen() : null;
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            Discard(open);
            Error = string.Format(System.Globalization.CultureInfo.InvariantCulture, DrawFailed, exception.GetType().Name);
            return;
        }
        if (!ended)
            return;
        Discard(open);
        if (!string.IsNullOrWhiteSpace(chosen))
            result = (generation, chosen);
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

    /// <summary>Closes the dialog and drops any result not taken yet.</summary>
    internal void Close()
    {
        result = null;
        shownThisFrame = false;
        if (dialog is { } open)
            Discard(open);
    }

    public void Dispose()
    {
        disposed = true;
        Close();
    }

    private void Discard(IStorageFolderDialog open)
    {
        dialog = null;
        try
        {
            open.Hide();
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            // Hiding only sets a flag; the dialog is dropped either way.
        }
    }

    /// <summary>
    /// The start folders, best first: the draft's nearest existing folder
    /// (when the draft is a valid local path), then the configured default's
    /// drive. File system checks; called only when the picker is opened.
    /// </summary>
    internal static IEnumerable<string> StartFolders(string? draft)
    {
        if (StorageDestination.Normalize(draft, out _) is { } full)
        {
            for (var folder = full; !string.IsNullOrEmpty(folder); folder = Path.GetDirectoryName(folder))
            {
                if (Directory.Exists(folder))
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

/// <summary>
/// Storage UI r1: Dalamud's public <see cref="FileDialog"/> (15.0.3.7) as a
/// folder picker, with its create-folder button disabled and its own sidebar
/// only (no RSC entries, so no earlier locations). Not modal.
/// </summary>
internal sealed class DalamudStorageFolderDialog : IStorageFolderDialog
{
    private readonly FileDialog dialog;

    internal DalamudStorageFolderDialog(string start)
    {
        // Directory mode (no filters), one selection, the current folder when nothing in it is selected.
        dialog = new FileDialog("rsc-storage-folder", StorageFolderPicker.Title, string.Empty, start, ".", string.Empty, 1, false,
            ImGuiFileDialogFlags.SelectOnly | ImGuiFileDialogFlags.DisableCreateDirectoryButton);
        dialog.Show();
    }

    public bool Draw() => dialog.Draw();

    public string? Chosen() => dialog.GetIsOk() && dialog.GetResults() is [var first, ..] ? first : null;

    public void Hide() => dialog.Hide();
}
