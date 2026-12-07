using System.Collections.Concurrent;
using System.Globalization;
using System.Numerics;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface.Utility.Raii;
using RSyncStageCraft.Core.Appearance;
using RSyncStageCraft.Core.Protocol;
using RSyncStageCraft.Core.Actors.Humans;

namespace RSyncStageCraft.Ui;

/// <summary>
/// The Appearances tab of the main window (a window of its own
/// before, hence the name). Appearances: the human looks (save, upload and
/// publish, <see cref="HumanLookControls"/>), and the owner's entries (rename,
/// publish to this private group, unpublish, delete). Other group members' published entries
/// are listed read-only; the server enforces ownership anyway. Nothing is
/// applied to any character or puppet here, and nothing is written to
/// Glamourer's design library.
/// <para>
/// T-1 (UI only): two subtabs. Saved looks holds the human-look controls;
/// Shared looks holds the server storage line and the two server lists, each
/// with a name search and a list of bounded height. My appearances also has a
/// folder filter and Move (F0): Move sends only the entry's Folder (the
/// server's existing metadata; empty clears it), so its name, description,
/// publication and bundle stay as they are. A folder is a label: nothing is
/// moved on disk, and there are no empty folders or folder operations.
/// </para>
/// <para>
/// Threading: work runs on the thread pool one operation at a time; its
/// completion is queued and applied by <see cref="ProcessCompletions"/>,
/// which the main window calls every frame while it is open, so every field
/// below is read and written on the draw thread only.
/// </para>
/// <para>
/// Lifecycle: entering the tab, or opening the main
/// window on it, refreshes the list as opening the window did. Switching to
/// another tab keeps a running operation.
/// </para>
/// </summary>
internal sealed class AppearanceWindow
{
    private static readonly Vector4 Good = new(0.45f, 0.85f, 0.45f, 1f);
    private static readonly Vector4 Waiting = new(0.95f, 0.8f, 0.35f, 1f);
    private static readonly Vector4 Bad = new(0.95f, 0.45f, 0.4f, 1f);

    private readonly PluginConnection connection;
    private readonly Action<string>? log;
    // UI 1: the human-look controls, separated from the removed debug test panel.
    private readonly HumanLookControls humanLooks = new();
    // I1: each listed bundle's manifest format (immutable per bundle id), read with AllowHumanPackages.
    private readonly Dictionary<ContentHash, int> formats = [];
    // I1 r1: the HV-6 run's count of ended uploads last seen (null until first seen).
    private int? uploadsSeen;
    private readonly ConcurrentQueue<Action> completions = new();
    private readonly Dictionary<ContentHash, int> fileCounts = [];
    private readonly Dictionary<ContentHash, string> renameDrafts = [];
    // T-1: each own entry's folder box while it differs from the entry's folder, the lists' name searches,
    // and My appearances' folder filter (null: all folders; empty: entries with no folder).
    private readonly Dictionary<ContentHash, string> folderDrafts = [];
    private string mineSearch = string.Empty;
    private string othersSearch = string.Empty;
    private string? folderFilter;
    // T-1 r1: one selection per catalogue, by bundle id; details and actions are drawn outside the list.
    private ContentHash? selectedMine;
    private ContentHash? selectedOther;
    // U-T1-2: the last result line; a later successful load clears one it superseded.
    private readonly AppearanceWindowMessage message = new();
    private AppearanceUsage? usage;
    private IReadOnlyList<AppearanceBundleSummary> bundles = [];
    private CancellationTokenSource? operation;
    private string? busyLabel;
    private ContentHash? confirmDelete;
    private bool refreshAfter;

    internal AppearanceWindow(PluginConnection connection, Action<string>? log = null)
    {
        this.connection = connection;
        this.log = log;
    }

    private bool Busy => busyLabel is not null;

    internal const string ServerStorageNote =
        "Your space in the connected server's appearance catalogue (My appearances). Storage on this PC (saved looks and the download cache) " +
        "is shown in Settings, under Storage.";
    internal const string MoveNote =
        "Sets this entry's folder on the server; an empty folder removes it from its folder. Only the folder changes: its name, description, " +
        "publication and files stay as they are. A folder is a label: nothing is moved on disk.";

    /// <summary>
    /// Applies finished operations. The main window calls this every frame
    /// while it is open, whichever tab is shown, as the Appearances window's
    /// own draw did while it was open.
    /// </summary>
    internal void ProcessCompletions()
    {
        while (completions.TryDequeue(out var completion))
            completion();
    }

    /// <summary>The tab was entered, or the main window opened on it.</summary>
    internal void Entered()
    {
        ProcessCompletions();
        // Review r1, finding 5: this refresh already covers an upload that ended while the tab was hidden.
        if (connection.HumanShared is { } run)
            uploadsSeen = run.UploadsEnded;
        Refresh();
    }

    internal void Draw()
    {
        ProcessCompletions();
        if (connection.Appearance is not { } authoring)
        {
            ImGui.TextColored(Bad, "Appearances are unavailable: the appearance cache folder could not be prepared.");
            return;
        }

        // Not being connected is shown by the main window's banner.
        var self = connection.Service.SelfUserId;
        if (busyLabel is { } label)
        {
            ImGui.TextColored(Waiting, label);
            ImGui.SameLine();
            if (ImGui.Button("Cancel"))
                operation?.Cancel();
        }
        if (message.Text is { } text)
            ImGui.TextWrapped(text);

        // T-1: the busy line and the last result stay above both subtabs.
        using (var bar = ImRaii.TabBar("##appearance-subtabs"))
        {
            if (bar.Success)
            {
                using (var saved = ImRaii.TabItem("Saved looks"))
                {
                    // UI 1: the human looks (save, upload, then publish and choose in My appearances).
                    if (saved.Success)
                        humanLooks.Draw(connection);
                }
                using (var shared = ImRaii.TabItem("Shared looks"))
                {
                    // Candidate P: the older capture controls are retired in both builds; existing entries are still listed.
                    if (shared.Success)
                    {
                        DrawUsage();
                        ImGui.Spacing();
                        ImGui.Separator();
                        DrawEntries(authoring, self);
                    }
                }
            }
        }
        // Whichever subtab is shown: an ended upload still reloads the list.
        RefreshAfterHumanUpload();
    }

    /// <summary>
    /// I1 r1: once each time an upload (Upload &amp; Publish, or the console's upload) ends, its outcome is shown and the
    /// list is reloaded (after the running operation, if any), so the entry
    /// and its current state appear (Publish when it is private). Nothing else is sent.
    /// </summary>
    private void RefreshAfterHumanUpload()
    {
        if (connection.HumanShared is not { } run)
            return;
        var ended = run.UploadsEnded;
        if (uploadsSeen is not { } seen)
        {
            uploadsSeen = ended;
            return;
        }
        if (ended == seen)
            return;
        uploadsSeen = ended;
        if (run.LastUpload is { } line)
            message.Set("Last upload: " + line);
        if (Busy)
            refreshAfter = true;
        else
            Refresh(afterOperation: true);
    }

    /// <summary>The main window closed: finished operations are applied; nothing else changes.</summary>
    internal void MainWindowClosed() => ProcessCompletions();

    private void DrawUsage()
    {
        using var disabled = ImRaii.Disabled(Busy);
        if (ImGui.Button("Refresh"))
            Refresh();
        ImGui.SameLine();
        if (usage is { } current)
        {
            ImGui.TextUnformatted(
                $"Server storage: {AppearanceCaptureText.Size(current.UsedBytes)} of {AppearanceCaptureText.Size(current.QuotaBytes)} used · " +
                $"{current.Entries} of {current.EntryLimit} entries");
        }
        else
        {
            ImGui.TextDisabled("Server storage: could not be read (press Refresh).");
        }
        HumanLookControls.Info(ServerStorageNote);
    }

    private void DrawEntries(AppearanceAuthoring authoring, RscUserId? self)
    {
        var mine = bundles.Where(bundle => self is { } user && bundle.Owner == user.Value).ToList();
        var others = bundles.Where(bundle => self is not { } user || bundle.Owner != user.Value).ToList();
        // T-1 r1: a selection whose entry is gone is dropped, with any edit or delete state that belonged to it.
        var chosenMine = selectedMine is { } mineId ? mine.FirstOrDefault(bundle => bundle.BundleId == mineId) : null;
        if (chosenMine is null)
            SelectMine(null);
        var chosenOther = selectedOther is { } otherId ? others.FirstOrDefault(bundle => bundle.BundleId == otherId) : null;
        if (chosenOther is null)
            selectedOther = null;

        ImGui.TextUnformatted($"My appearances ({mine.Count})");
        ImGui.TextDisabled(AppearanceCaptureText.UnpublishNotice);
        // Grouped revision C5 (item 4): disconnected or not signed in is its own state, not an empty list.
        if (UiText.NotCurrent(HumanUploadGate.Refusal(connection.Service.Status.State, self)) is { } stale)
            ImGui.TextColored(Waiting, stale);
        // T-1: a name search and the folder filter, then a list of bounded height.
        ImGui.SetNextItemWidth(UiText.Scaled(220));
        ImGui.InputTextWithHint("##mine-search", "Search my appearances by name", ref mineSearch, 64);
        ImGui.SameLine();
        DrawFolderFilter(mine);
        var shownMine = mine.Where(bundle => AppearanceListFilter.Matches(bundle.Name, mineSearch) &&
            AppearanceListFilter.InFolder(bundle.Folder, folderFilter)).ToList();
        ImGui.TextDisabled(UiText.ListLine("entries", mine.Count, shownMine.Count, "Upload & Publish in Saved looks adds one."));
        // T-1 r1: compact rows only; choosing one sends nothing. Its details and actions are drawn below the list.
        using (var list = ImRaii.Child("##mine-list", new Vector2(-1, UiText.Scaled(180)), true))
        {
            if (list.Success)
            {
                foreach (var bundle in shownMine)
                {
                    var human = formats.ContainsKey(bundle.BundleId) && HumanRow(bundle, self).IsHumanLook;
                    if (Row("mine-" + bundle.BundleId.Value, selectedMine == bundle.BundleId,
                            $"{Label(bundle)} · {(bundle.Published ? "published" : "private")}{(human ? " · " + HumanLookCatalogue.Kind : string.Empty)} · " +
                            FolderText(bundle.Folder)))
                        SelectMine(bundle.BundleId);
                }
            }
        }
        // T-1 r2: resolved again after the rows, so a row clicked this frame is the one whose details and actions follow.
        chosenMine = selectedMine is { } clickedMine ? mine.FirstOrDefault(bundle => bundle.BundleId == clickedMine) : null;
        if (chosenMine is not null)
            DrawOwnEntry(authoring, chosenMine);
        else
            ImGui.TextDisabled("Choose an entry in the list to see its details and actions.");

        ImGui.Spacing();
        ImGui.Separator();
        ImGui.TextUnformatted($"Published by others in the group ({others.Count})");
        ImGui.SetNextItemWidth(UiText.Scaled(220));
        ImGui.InputTextWithHint("##others-search", "Search by name", ref othersSearch, 64);
        var shownOthers = others.Where(bundle => AppearanceListFilter.Matches(bundle.Name, othersSearch)).ToList();
        ImGui.TextDisabled(UiText.ListLine("published looks", others.Count, shownOthers.Count, string.Empty));
        using (var list = ImRaii.Child("##others-list", new Vector2(-1, UiText.Scaled(150)), true))
        {
            if (list.Success)
            {
                foreach (var bundle in shownOthers)
                {
                    if (Row("other-" + bundle.BundleId.Value, selectedOther == bundle.BundleId, $"{Label(bundle)} · by {OwnerLabel(bundle)}"))
                        selectedOther = bundle.BundleId;
                }
            }
        }
        // Others' entries stay read-only: details only, no action. T-1 r2: resolved again after the rows, as above.
        chosenOther = selectedOther is { } clickedOther ? others.FirstOrDefault(bundle => bundle.BundleId == clickedOther) : null;
        if (chosenOther is not null)
            DrawOtherDetails(chosenOther, self);
    }

    /// <summary>
    /// T-1 r1: one compact selectable row. Its ImGui identity is
    /// <paramref name="identity"/> (the bundle id), and its text is drawn
    /// literally, so a name or folder holding "##" is shown in full.
    /// </summary>
    private static bool Row(string identity, bool selected, string text)
    {
        using var id = ImRaii.PushId(identity);
        var pressed = ImGui.Selectable("##row", selected);
        ImGui.SameLine();
        ImGui.TextUnformatted(text);
        return pressed;
    }

    /// <summary>T-1 r1: changing (or losing) My appearances' selection drops the drafts and an armed delete.</summary>
    private void SelectMine(ContentHash? bundleId)
    {
        if (selectedMine == bundleId)
            return;
        selectedMine = bundleId;
        confirmDelete = null;
        renameDrafts.Clear();
        folderDrafts.Clear();
    }

    /// <summary>T-1 r1: another member's entry, read-only.</summary>
    private void DrawOtherDetails(AppearanceBundleSummary bundle, RscUserId? self)
    {
        using var id = ImRaii.PushId("other-details");
        ImGui.Separator();
        ImGui.TextUnformatted(Label(bundle));
        // I1: another member's human look is labelled as one (it is used for human actors).
        if (formats.ContainsKey(bundle.BundleId) && HumanRow(bundle, self).IsHumanLook)
        {
            ImGui.SameLine();
            ImGui.TextColored(Waiting, HumanLookCatalogue.Kind);
        }
        ImGui.TextDisabled($"by {OwnerLabel(bundle)} · {AppearanceCaptureText.Size(bundle.TotalBytes)} · " +
            $"created {bundle.CreatedAt.ToLocalTime().ToString("g", CultureInfo.CurrentCulture)} · {FolderText(bundle.Folder)}");
        if (bundle.Description.Length > 0)
        {
            ImGui.PushTextWrapPos(0f);
            ImGui.TextUnformatted(bundle.Description);
            ImGui.PopTextWrapPos();
        }
    }

    /// <summary>
    /// T-1: My appearances' folder filter: all folders, no folder, or one
    /// folder in use (exactly as stored). A chosen folder that is no longer
    /// in use falls back to all folders. T-1 r1: the combo is an arrow only
    /// and the current filter is drawn beside it literally; each folder row
    /// has its own index identity and literal text, so "##" is shown as typed.
    /// </summary>
    private void DrawFolderFilter(IReadOnlyList<AppearanceBundleSummary> mine)
    {
        var folders = AppearanceListFilter.Folders(mine.Select(bundle => bundle.Folder));
        if (folderFilter is { Length: > 0 } current && !folders.Contains(current, StringComparer.Ordinal))
            folderFilter = null;
        // T-1 r2: a successful BeginCombo makes its popup the current window, so the options and EndCombo come
        // first, and the caption is drawn after them, back in the parent window.
        if (ImGui.BeginCombo("##mine-folder", string.Empty, ImGuiComboFlags.NoPreview))
        {
            if (Row("folder-all", folderFilter is null, "All folders"))
                folderFilter = null;
            if (Row("folder-none", folderFilter is { Length: 0 }, "No folder"))
                folderFilter = string.Empty;
            for (var index = 0; index < folders.Count; index++)
            {
                if (Row("folder-" + index.ToString(CultureInfo.InvariantCulture), folderFilter == folders[index], folders[index]))
                    folderFilter = folders[index];
            }
            ImGui.EndCombo();
        }
        ImGui.SameLine();
        ImGui.TextUnformatted("Folder: " + (folderFilter is null ? "All folders" : folderFilter.Length == 0 ? "No folder" : folderFilter));
    }

    private static string FolderText(string? folder) => string.IsNullOrEmpty(folder) ? "no folder" : "folder " + folder;

    private void DrawOwnEntry(AppearanceAuthoring authoring, AppearanceBundleSummary bundle)
    {
        using var id = ImRaii.PushId(bundle.BundleId.Value);
        ImGui.Separator();
        ImGui.TextUnformatted(Label(bundle));
        ImGui.SameLine();
        if (bundle.Published)
            ImGui.TextColored(Good, "published to the group");
        else
            ImGui.TextDisabled("private");
        var human = HumanRow(bundle, connection.Service.SelfUserId);
        if (human.IsHumanLook)
        {
            ImGui.SameLine();
            ImGui.TextColored(Waiting, HumanLookCatalogue.Kind);
        }
        ImGui.TextDisabled($"{AppearanceCaptureText.Size(bundle.TotalBytes)} · created {bundle.CreatedAt.ToLocalTime().ToString("g", CultureInfo.CurrentCulture)} · " +
            FolderText(bundle.Folder));

        using var disabled = ImRaii.Disabled(Busy);
        if (!renameDrafts.TryGetValue(bundle.BundleId, out var draft))
            draft = bundle.Name;
        ImGui.SetNextItemWidth(UiText.Scaled(240));
        if (ImGui.InputText("##name", ref draft, 64))
            renameDrafts[bundle.BundleId] = draft;
        ImGui.SameLine();
        var renameBlock = UiText.RenameBlock(AppearanceAuthoring.IsValidName(draft), draft.Trim() == bundle.Name);
        using (ImRaii.Disabled(renameBlock is not null))
        {
            if (ImGui.Button("Rename"))
            {
                var name = draft.Trim();
                Edit(authoring, "Renaming...", token => authoring.Client.UpdateBundleAsync(bundle.BundleId, new AppearanceBundleEdit(Name: name), token), "Renamed.");
            }
        }
        // Grouped revision C5 (item 1): the disabled Rename says why.
        if (renameBlock is not null)
            HumanLookControls.ItemTooltip(renameBlock);
        DrawMove(authoring, bundle);
        if (human.IsHumanLook)
        {
            DrawHumanLookOperations(authoring, human);
            return;
        }
        if (ImGui.Button(bundle.Published ? "Unpublish" : "Publish to the group"))
        {
            var published = !bundle.Published;
            Edit(authoring, published ? "Publishing..." : "Unpublishing...",
                token => authoring.Client.UpdateBundleAsync(bundle.BundleId, new AppearanceBundleEdit(Published: published), token),
                published ? "Published to the group." : "Unpublished. " + AppearanceCaptureText.UnpublishNotice);
        }
        ImGui.SameLine();
        if (confirmDelete == bundle.BundleId)
        {
            if (ImGui.Button("Really delete"))
            {
                confirmDelete = null;
                Edit(authoring, "Deleting...", token => authoring.Client.DeleteBundleAsync(bundle.BundleId, token), "Deleted.");
            }
            ImGui.SameLine();
            if (ImGui.Button("Keep"))
                confirmDelete = null;
            // Grouped revision C5 (item 5): the question names the entry and the scope.
            ImGui.TextColored(Waiting, UiText.DeleteEntryQuestion(Label(bundle)));
        }
        else if (ImGui.Button("Delete"))
        {
            confirmDelete = bundle.BundleId;
        }
    }

    /// <summary>
    /// T-1 (F0): the folder box and Move. Move sends only Folder (empty
    /// clears it), checked first by the server's recorded rule; the server
    /// checks again and its answer is shown as it is, with no retry.
    /// </summary>
    private void DrawMove(AppearanceAuthoring authoring, AppearanceBundleSummary bundle)
    {
        var stored = bundle.Folder ?? string.Empty;
        if (!folderDrafts.TryGetValue(bundle.BundleId, out var draft))
            draft = stored;
        ImGui.SetNextItemWidth(240);
        if (ImGui.InputTextWithHint("##folder", "Folder (empty: no folder)", ref draft, 256))
            folderDrafts[bundle.BundleId] = draft;
        ImGui.SameLine();
        var refusal = AppearanceFolderName.Refusal(draft);
        var unchanged = string.Equals(draft, stored, StringComparison.Ordinal);
        using (ImRaii.Disabled(refusal is not null || unchanged))
        {
            if (ImGui.Button("Move") && refusal is null && !unchanged)
            {
                var folder = draft;
                Edit(authoring, folder.Length == 0 ? "Removing from its folder..." : "Moving...",
                    token => authoring.Client.UpdateBundleAsync(bundle.BundleId, new AppearanceBundleEdit(Folder: folder), token),
                    folder.Length == 0 ? "Removed from its folder." : $"Moved to the folder \"{folder}\".");
            }
        }
        HumanLookControls.ItemTooltip(refusal is { } why ? "Move: " + why + "."
            : unchanged ? "Type a folder name (empty: no folder), then press Move. " + MoveNote
            : MoveNote);
        if (refusal is not null)
        {
            ImGui.SameLine();
            ImGui.TextColored(Waiting, refusal);
        }
    }

    /// <summary>
    /// I1: an own human look's operations, each one request kind: Publish
    /// (only Published: true), Unpublish (only Published: false; the look
    /// stays), Delete (confirmed; the only delete). A 409 is shown as its
    /// reason and nothing is retried. Use in Actors only chooses the look.
    /// </summary>
    private void DrawHumanLookOperations(AppearanceAuthoring authoring, HumanLookRow human)
    {
        var bundle = human.Bundle;
        // I1 r1 (A6): a courtesy guard from the human host's last snapshot of this scene; the server's 409 decides elsewhere and in a race.
        var usedHere = connection.HumanShared?.HostStatus.UsedHere(bundle.BundleId) == true;
        if (!bundle.Published)
        {
            if (ImGui.Button("Publish"))
                Run(authoring, "Publishing...", token => HumanLookCatalogue.PublishAsync(authoring.Client, bundle.BundleId, token),
                    result => HumanLookDone(result, "Published to the group. It can now be placed from Actors."));
        }
        else
        {
            using (ImRaii.Disabled(usedHere))
            {
                if (ImGui.Button("Unpublish") && !usedHere)
                    Run(authoring, "Unpublishing...", token => HumanLookCatalogue.UnpublishAsync(authoring.Client, bundle.BundleId, token),
                        result => HumanLookDone(result, "Unpublished. The look stays in your catalogue, private."));
            }
            // Grouped revision C5 (item 1).
            if (usedHere)
                HumanLookControls.ItemTooltip(UiText.UsedHere);
        }
        ImGui.SameLine();
        if (usedHere && confirmDelete == bundle.BundleId)
            confirmDelete = null;
        if (confirmDelete == bundle.BundleId)
        {
            if (ImGui.Button("Really delete"))
            {
                confirmDelete = null;
                Run(authoring, "Deleting...", token => HumanLookCatalogue.DeleteAsync(authoring.Client, bundle.BundleId, token),
                    result => HumanLookDone(result, "Deleted."));
            }
            ImGui.SameLine();
            if (ImGui.Button("Keep"))
                confirmDelete = null;
            // Grouped revision C5 (item 5).
            ImGui.TextColored(Waiting, UiText.DeleteEntryQuestion(Label(bundle)));
        }
        else
        {
            using (ImRaii.Disabled(usedHere))
            {
                if (ImGui.Button("Delete") && !usedHere)
                    confirmDelete = bundle.BundleId;
            }
            // Grouped revision C5 (item 1).
            if (usedHere)
                HumanLookControls.ItemTooltip(UiText.UsedHere);
        }
        if (HumanLookSelection.CanUseInActors(human, connection.Service.SelfUserId))
        {
            ImGui.SameLine();
            if (ImGui.Button("Use in Actors"))
            {
                connection.HumanLooks.Choose(bundle.BundleId);
                message.Set($"\"{HumanLookChoice.Name(human)}\" is chosen for Actors: open Actors and press Place human here.");
            }
        }
        if (usedHere)
            ImGui.TextColored(Waiting, HumanLookCatalogue.UsedHere);
    }

    private void HumanLookDone(AppearanceTransferResult result, string success)
    {
        message.Set(HumanLookCatalogue.Outcome(result, success), superseded: !result.Succeeded);
        refreshAfter = true;
    }

    /// <summary>I1: the bundle's classification from its recorded manifest format (unclassified while unread).</summary>
    private HumanLookRow HumanRow(AppearanceBundleSummary bundle, RscUserId? self) =>
        new(bundle, formats.TryGetValue(bundle.BundleId, out var format) ? format : null,
            self is { IsValid: true } me && bundle.Owner == me.Value);

    private string Label(AppearanceBundleSummary bundle)
    {
        var name = bundle.Name.Length > 0 ? bundle.Name : "(unnamed) " + bundle.BundleId.Value[..12];
        return fileCounts.TryGetValue(bundle.BundleId, out var files) && files == 0
            ? $"{name}  [{AppearanceCaptureText.StateOnlyLabel}]"
            : name;
    }

    private string OwnerLabel(AppearanceBundleSummary bundle) =>
        connection.Service.OwnerDisplayName(new RscUserId(bundle.Owner)) ?? bundle.Owner;

    private void Edit(AppearanceAuthoring authoring, string label, Func<CancellationToken, Task<AppearanceTransferResult>> action, string success) =>
        Run(authoring, label, action, result =>
        {
            message.Set(result.Succeeded ? success : result.Message, superseded: !result.Succeeded);
            refreshAfter = true;
        });

    /// <summary>
    /// Reloads usage and the entry list (and which entries carry files).
    /// U-T1-2: a successful load clears a message it superseded (an earlier
    /// failed load's or a refused transfer's), unless it is the reload that
    /// follows that very operation (<paramref name="afterOperation"/>), whose result stays shown.
    /// </summary>
    private void Refresh(bool afterOperation = false)
    {
        if (Busy || connection.Appearance is not { } authoring)
            return;
        var known = fileCounts.Keys.ToHashSet();
        // I1 r1: the rows are applied for the account this load ran as, and only if no newer load was applied first.
        var lookTicket = connection.HumanLooks.BeginLoad();
        var loadedAs = connection.Service.SelfUserId;
        Run(authoring, "Loading appearances...", async token =>
        {
            var usageRead = await authoring.Client.GetUsageAsync(token).ConfigureAwait(false);
            var list = await authoring.Client.ListBundlesAsync(token).ConfigureAwait(false);
            var counts = new Dictionary<ContentHash, int>();
            var read = new Dictionary<ContentHash, int>();
            if (list.Result.Succeeded)
            {
                foreach (var bundle in list.Bundles.Where(bundle => !known.Contains(bundle.BundleId)))
                {
                    // I1: format-3 manifests are read too, only to classify human looks (the listing carries no format).
                    var manifest = await authoring.Client.GetManifestAsync(bundle.BundleId, token, AppearanceManifestReadOptions.AllowHumanPackages)
                        .ConfigureAwait(false);
                    if (manifest.Manifest is { } current)
                    {
                        counts[bundle.BundleId] = current.Files.Count;
                        read[bundle.BundleId] = current.FormatVersion;
                    }
                }
            }
            return (usageRead, list, counts, read);
        }, loaded =>
        {
            if (loaded.usageRead.Usage is { } current)
                usage = current;
            if (!loaded.list.Result.Succeeded)
            {
                message.Set(loaded.list.Result.Message, superseded: true);
                return;
            }
            bundles = loaded.list.Bundles;
            renameDrafts.Clear();
            folderDrafts.Clear();
            var present = bundles.Select(bundle => bundle.BundleId).ToHashSet();
            foreach (var stale in fileCounts.Keys.Where(id => !present.Contains(id)).ToList())
                fileCounts.Remove(stale);
            foreach (var (id, count) in loaded.counts)
                fileCounts[id] = count;
            foreach (var stale in formats.Keys.Where(id => !present.Contains(id)).ToList())
                formats.Remove(stale);
            foreach (var (id, format) in loaded.read)
                formats[id] = format;
            if (!afterOperation)
                message.LoadSucceeded();
            connection.HumanLooks.CompleteLoad(lookTicket, loadedAs, bundles.Select(bundle => HumanRow(bundle, loadedAs)).ToArray());
        }, keepMessage: true);
    }

    /// <summary>
    /// Runs one operation at a time off the framework thread; Cancel stops it.
    /// The completion is queued and applied on the draw thread.
    /// </summary>
    /// <param name="authoring">The authoring instance <paramref name="action"/> uses, as the draw captured it (Codex's review of
    /// 57aab98: never read again here, so the session checked is the session used).</param>
    private void Run<T>(AppearanceAuthoring authoring, string label, Func<CancellationToken, Task<T>> action, Action<T> completed, bool keepMessage = false)
    {
        if (busyLabel is not null)
            return;
        busyLabel = label;
        var cancel = new CancellationTokenSource();
        operation = cancel;
        if (!keepMessage)
            message.Set(null);
        // Live data root (design r6, section 4): the session this draw read, passed in with the action that uses it; the operation
        // runs only in that same session.
        var captured = authoring;
        _ = Task.Run(async () =>
        {
            Action apply;
            try
            {
                // One top-level storage operation (it waits while a data root switch holds the latch).
                using var storage = await connection.EnterAppearanceAsync(captured, cancel.Token).ConfigureAwait(false);
                var result = await action(cancel.Token).ConfigureAwait(false);
                apply = () => completed(result);
            }
            catch (OperationCanceledException)
            {
                apply = () => message.Set("Cancelled.");
            }
            catch (StorageSessionChangedException)
            {
                apply = () => message.Set("The data root changed while this started; nothing was sent. Try again.");
            }
            catch (Exception exception) when (exception is not OutOfMemoryException)
            {
                // Never the exception text (it could name a local path); its
                // type goes to the log.
                var type = exception.GetType().Name;
                apply = () =>
                {
                    log?.Invoke($"RSC appearance operation \"{label}\" failed ({type}).");
                    message.Set(AppearanceOperationText.FailedText);
                };
            }
            completions.Enqueue(() =>
            {
                try
                {
                    apply();
                }
                catch (Exception exception) when (exception is not OutOfMemoryException)
                {
                    log?.Invoke($"RSC appearance result could not be applied ({exception.GetType().Name}).");
                    message.Set(AppearanceOperationText.FailedText);
                }
                finally
                {
                    operation = null;
                    busyLabel = null;
                    cancel.Dispose();
                }
                // A change was made: reload the list once the operation is over.
                if (refreshAfter)
                {
                    refreshAfter = false;
                    Refresh(afterOperation: true);
                }
            });
        });
    }
}

/// <summary>
/// U-T1-2: the Appearances tab's one result line. A message from a failed
/// load or a refused transfer is marked superseded-by-load: the next
/// successful load (other than the reload that follows that operation)
/// clears it. Any other result, and a current error, stays until replaced.
/// </summary>
internal sealed class AppearanceWindowMessage
{
    private bool supersededByLoad;

    internal string? Text { get; private set; }

    internal void Set(string? text, bool superseded = false)
    {
        Text = text;
        supersededByLoad = superseded && text is not null;
    }

    /// <summary>A load succeeded: a message it superseded is cleared.</summary>
    internal void LoadSucceeded()
    {
        if (!supersededByLoad)
            return;
        Text = null;
        supersededByLoad = false;
    }
}
