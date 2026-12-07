using System.Numerics;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface;
using Dalamud.Interface.Utility.Raii;
using RSyncStageCraft.Core.Actors.Humans;
using RSyncStageCraft.Core.Appearance;
using RSyncStageCraft.Core.Connection;

namespace RSyncStageCraft.Ui;

/// <summary>
/// UI 1: the Appearances tab's human-look controls, separated from the removed
/// debug test panel. Save as human look queues the same capture step as
/// before (and as the console); Upload &amp; Publish queues the console's
/// <c>upload-publish</c> step; both steps run their own checks again. Save
/// captures your own character into this client's local store and never
/// uploads; UI 2: Save and Load saved looks also run while connected (both
/// stay local). Upload &amp; Publish, connected at SyncReady and signed in,
/// uploads a saved look, publishes it to the group only once the upload is
/// confirmed, and then chooses it for Actors; it never places. Candidate S:
/// Save has no Customize+ choice: it stores your active normal Customize+
/// profile when there is one, saves without one only when Customize+ is
/// confirmed not loaded or confirms there is no active normal profile, and
/// refuses on any other profile failure. Upload has no choice either: it
/// sends the profile already stored with the look, or none, and never reads
/// your current profile. Nothing in Customize+ is changed at either step.
/// Candidate S also adds, for the chosen saved look, Rename and a confirmed
/// Delete saved look (local only), and Redraw my character beside Save (one
/// request per press, no capture after it, no retry). Candidate S r4 (UI
/// only): the explanations are in word-wrapped tooltips (an info marker
/// beside a heading or field, or the button's own hover, which also works
/// while it is disabled and then names why); errors, refusals and results
/// stay visible in the panel. T-1 (UI only, in the Saved looks subtab):
/// Save a look... opens a popup holding the label and Save as human look;
/// the popup's save is matched to its outcome by a ticket, so only that
/// save's result closes the popup or chooses the new look (by its short id,
/// clearing the search if it would hide it). The saved looks are a searchable
/// list of bounded height, and the chosen look is kept by its short id.
/// </summary>
internal sealed class HumanLookControls
{
    private static readonly Vector4 Waiting = new(0.95f, 0.8f, 0.35f, 1f);
    private static readonly Vector4 Bad = new(0.95f, 0.45f, 0.4f, 1f);

    private string lookLabel = "My human look";
    // T-1: the chosen saved look by its short id (its identity, kept across a rename), and the list's name search.
    private string selectedId = string.Empty;
    private string savedSearch = string.Empty;
    // The storage run's list generation last acted on (0: nothing asked yet).
    // Live data root: the list generation the shown list answers, and the automatic list asked for (its generation and
    // ListsDone when asked), retried at most once a second while refused.
    private int listSeen;
    // Grouped revision C5 (item 6): the list generation the chosen look belongs to.
    private int boundGeneration;
    private (int Generation, int Done)? listAsked;
    private long nextListTry;
    // T-1: the save this UI's popup started (0: none), that save's refusal shown in the popup, the last save's
    // result line (kept visible after the popup closes), and a request to close the popup on this frame.
    private long saveTicket;
    private string? saveRefusal;
    // T-1 r1: a saved look whose reload failed (its short id, chosen once a list holds it), and the popup's note for it.
    private string? revealId;
    private string? saveNotice;
    private string? lastSave;
    // Grouped revision C7: the last save's BC7 result (compact line, full summary on its marker); null without BC7.
    private AppearanceBc7Outcome? lastSaveBc7;
    private bool closeSavePopup;
    // BC7 brief r4: the Save popup's option, for the next save only (cleared each time the popup opens; never remembered).
    private bool saveBc7;
    // Candidate S: the rename box's text while renaming, and the short id of the saved look whose delete is armed.
    private string? renameText;
    private string? deleteArmed;

    internal const string HumanLooksTitle = "Human looks";
    internal const string Intro =
        "A human look is your own character's modded appearance (Penumbra files and Glamourer state), optionally with a Customize+ profile. " +
        "It is the only kind of appearance that can be placed as a human actor in Actors.";
    internal const string StepSave = "1. Save your look on this client";
    internal const string StepUpload = "2. Upload & Publish a saved look";
    internal const string StepPublish = "3. Place it in Actors";
    internal const string StepPublishNote =
        "When Upload & Publish reports Ready in Actors, open Actors and press Place human here. Placement is a separate step. " +
        "My appearances also provides Publish, Unpublish, Delete and Use in Actors.";
    internal const string SaveNeedsIdle =
        "Save as human look waits until no human actor is shown or prepared on this client and no stored files are held.";
    internal const string LocalOnlyNote =
        "Saving and loading stay on this client, connected or not. Nothing is uploaded until you press Upload & Publish.";
    // Candidate S: what Save reads, and when a profile is stored. Candidate S r4: the same disclosure, in three tooltip sections.
    internal const string SaveReadsHeading = "What Save reads";
    internal const string SaveReads =
        "Your character's Penumbra files and Glamourer state, and your active normal Customize+ profile, in each of two snapshots " +
        "(before and after the files are copied). Both snapshots must match, or nothing is saved.";
    internal const string SaveProfileHeading = "Customize+";
    internal const string SaveProfile =
        "If you have an active normal profile, it is stored with this saved look automatically. If Customize+ is not loaded, or it reports " +
        "no active normal profile, the look is saved without one. If the profile cannot be read, or is incompatible, malformed or has no " +
        "usable bone, nothing is saved. The result line says whether a profile was stored.";
    internal const string SaveLimitsHeading = "Limits";
    internal const string SaveLimits =
        "Nothing in Customize+ is changed. Temporary profiles, the Customize+ editor and its global default profile cannot be read. " +
        "Customize+ does not report whether it is turned off in its settings: while it is still loaded, an active profile is stored even then.";
    internal const string PendingNote = "An operation is queued or running. Wait for its result.";
    internal const string RedrawLabel = "Redraw my character";
    internal const string RedrawNote =
        "Asks Penumbra to redraw your own character once. Nothing is captured, retried or changed in Glamourer, Penumbra's settings or Customize+.";
    internal const string StoredProfileNote =
        "This saved look has a stored Customize+ profile: Upload & Publish sends that stored profile, never your current one, and the group sees its proportions.";
    internal const string NoStoredProfile = "This saved look has no stored Customize+ profile, so it uploads without one.";
    internal const string UploadNote =
        "Uploads the selected saved look to My appearances and shares it with your private group (publishes it), with its stored Customize+ profile " +
        "if it has one. Your current Customize+ profile is never read. Publishing happens only after the upload is confirmed; " +
        "then the look is chosen in Actors. Placing stays a separate step.";
    internal const string AfterSaveNote =
        "Saves your look on this PC. When it is saved, this popup closes and the new look is listed and chosen below.";
    internal const string OpenSaveLabel = "Save a look...";
    internal const string OpenSaveNote = "Opens the Save popup: choose a label, then press Save as human look.";
    internal const string SavePopup = "Save a look##human-save";
    internal const string SavingNote = "Saving... The result appears here. Close waits for it.";
    internal const string Bc7Label = "Convert textures to BC7 (lossy, smaller)";
    internal const string Bc7Note =
        "For this save only. Uncompressed 32-bit textures (gear, body, hair and others, in any mod folder) are converted to BC7 by " +
        "Penumbra, into RSC's own folder. Penumbra's mod files are never changed: save again without this option to keep the original " +
        "look. BC7 is lossy, so the converted look can differ visibly, and an upload shares the converted files. Textures that are " +
        "already compressed, index maps (_id), and unsupported formats or sizes are kept as they are; the save's log line counts them " +
        "by reason. If a conversion cannot run or fails, the save is refused.";
    internal const string Bc7CancelNote =
        "Stops before the next texture and refuses the save. A conversion Penumbra is already running is not interrupted, and its result is not used.";
    internal const string RenameNote =
        "Changes this saved look's name on this PC only. Its published copy in My appearances and any placed actor are not changed.";
    internal const string DeleteNote =
        "Deletes this saved look from this PC only, after you confirm. Files another saved look uses are kept. " +
        "Its published copy in My appearances and any placed actor are not changed.";
    internal const string DeleteDisclosure =
        "Removes this saved look from this PC. Its published copy, if any, and any placed actor are not changed. Files another saved look uses are kept.";

    /// <summary>
    /// Draws the three steps. The runner publishes its status only when asked,
    /// so this asks every frame it is drawn, as the removed test panel did.
    /// </summary>
    internal void Draw(PluginConnection connection)
    {
        if (connection.HumanAppearanceDebug is not { } run)
            return;
        using var id = ImRaii.PushId("human-looks");
        run.Debug.RequestStatus();
        ImGui.TextUnformatted(HumanLooksTitle);
        ImGui.TextWrapped(Intro);
        var view = run.Debug.Snapshot();
        var state = connection.Service.Status.State;
        if (view.ActionPending)
            ImGui.TextDisabled(PendingNote);
        DrawProblems(view);

        ImGui.Spacing();
        DrawSave(run, view);
        ImGui.Spacing();
        DrawUpload(connection, run, view, state);
        ImGui.Spacing();
        ImGui.TextUnformatted(StepPublish);
        Info(StepPublishNote);
    }

    // Useful errors kept from the removed panel: a latched stop, and the last refusal or failure the runner logged.
    private static void DrawProblems(AppearanceDebugSnapshot view)
    {
        if (view.SharedStop is { } stop)
        {
            ImGui.PushTextWrapPos(0f);
            ImGui.TextColored(Bad, "Human actors are stopped on this client: " + stop);
            ImGui.PopTextWrapPos();
        }
        if (view.LastProblem is { } problem)
        {
            ImGui.PushTextWrapPos(0f);
            ImGui.TextColored(Waiting, "Last refusal or failure: " + problem);
            ImGui.PopTextWrapPos();
        }
    }

    private void DrawSave(HumanCatalogueRun run, AppearanceDebugSnapshot view)
    {
        ImGui.TextUnformatted(StepSave);
        Info(LocalOnlyNote);
        // T-1: only the outcome of the save this popup started is acted on; any other save's result is ignored here.
        // T-1 r1: it closes and chooses the look only when the shown list holds it; a saved look whose reload
        // failed keeps its identity (chosen once a later list holds it), and the popup stays open and says so.
        var step = AppearanceDebugState.Step(saveTicket, view);
        if (step != AppearanceSaveStep.Waiting && view.LastSave is { } outcome)
        {
            saveTicket = 0;
            lastSave = outcome.Text;
            lastSaveBc7 = outcome.Bc7;
            switch (step)
            {
                case AppearanceSaveStep.Revealed:
                    revealId = null;
                    Reveal(outcome.ShortId, view);
                    closeSavePopup = true;
                    break;
                case AppearanceSaveStep.SavedNotListed:
                    revealId = outcome.ShortId;
                    saveNotice = outcome.Listed
                        ? outcome.Text + " It is not in the reloaded list yet: press Load saved looks."
                        : outcome.Text;
                    break;
                default:
                    saveRefusal = outcome.Text;
                    break;
            }
        }
        else if (revealId is { } kept && view.Entries.Any(entry => entry.ShortId == kept))
        {
            // T-1 r1: a later list (Load saved looks) holds the saved look: choose it now.
            revealId = null;
            Reveal(kept, view);
        }
        using (ImRaii.Disabled(view.ActionPending || saveTicket != 0))
        {
            if (ImGui.Button(OpenSaveLabel))
            {
                saveRefusal = null;
                saveNotice = null;
                saveBc7 = false;
                ImGui.OpenPopup(SavePopup);
            }
        }
        ItemTooltip(saveTicket != 0 ? SavingNote : view.ActionPending ? PendingNote : OpenSaveNote);
        // Candidate S: one explicit redraw request per press; the runner checks again and never captures after it.
        ImGui.SameLine();
        using (ImRaii.Disabled(view.ActionPending || view.SharedBusy))
        {
            if (ImGui.Button(RedrawLabel))
                run.RequestStep(HumanCatalogueManageCommand.Redraw);
        }
        ItemTooltip(view.ActionPending ? PendingNote
            : view.SharedBusy ? "Redraw my character waits until no human actor is shown or prepared on this client." : RedrawNote);
        if (lastSave is { } saved)
        {
            ImGui.PushTextWrapPos(0f);
            ImGui.TextUnformatted("Last save: " + saved);
            ImGui.PopTextWrapPos();
            // C7: a BC7 save's counts in one short line; the groups (why textures were kept) on its marker. Not logged in Release.
            if (lastSaveBc7 is { } bc7)
            {
                ImGui.TextDisabled(bc7.Compact);
                Info(bc7.Summary);
            }
        }

        // T-1: a modal popup with no close button of its own; Close is disabled while its save runs.
        // Owner request (2026-11-26): the width stays fixed, so text wraps inside it, and the height (0) is fitted to the
        // contents at every frame, so a wrapped refusal, the notes and the buttons always fit with no scrolling or resizing.
        ImGui.SetNextWindowSize(new Vector2(ImGui.GetFontSize() * 30f, 0f), ImGuiCond.Always);
        // Owner request (2026-11-26): no resize grip, since the size is set every frame and a drag would be undone.
        using (var popup = ImRaii.PopupModal(SavePopup, ImGuiWindowFlags.NoResize))
        {
            if (popup.Success)
            {
                if (closeSavePopup)
                {
                    ImGui.CloseCurrentPopup();
                }
                else
                {
                    ImGui.SetNextItemWidth(UiText.Scaled(240));
                    using (ImRaii.Disabled(saveTicket != 0))
                        ImGui.InputText("Look label", ref lookLabel, 64);
                    // Candidate S: no Customize+ choice; the step reads the current profile and stores it when there is one.
                    // The marker follows the label box, not a wrapped refusal, so it is never pushed past the fixed width.
                    Info((SaveReadsHeading, SaveReads), (SaveProfileHeading, SaveProfile), (SaveLimitsHeading, SaveLimits));
                    // BC7 brief r4: off by default, for this save only; the lossy warning is on the info marker.
                    using (ImRaii.Disabled(saveTicket != 0))
                        ImGui.Checkbox(Bc7Label + "##save-bc7", ref saveBc7);
                    Info(Bc7Note);
                    // U-T1-1: why the last save was not written, directly below the label box, in short form.
                    if (saveRefusal is { } refusal)
                    {
                        ImGui.PushTextWrapPos(0f);
                        ImGui.TextColored(Bad, AppearanceSaveOutcome.PopupText(refusal));
                        ImGui.PopTextWrapPos();
                    }
                    var validLook = HumanCatalogueLabel.Normalize(lookLabel, out var lookRefusal) is not null;
                    // The runner keeps its own checks (game state, no human shown or prepared, no held files, the player re-checked).
                    var saveBlock = saveTicket != 0 ? SavingNote
                        : view.SharedBusy ? SaveNeedsIdle
                        : !validLook ? lookRefusal ?? "Choose a valid label."
                        : null;
                    using (ImRaii.Disabled(view.ActionPending || saveBlock is not null))
                    {
                        if (ImGui.Button("Save as human look"))
                        {
                            saveRefusal = null;
                            saveNotice = null;
                            revealId = null;
                            saveTicket = run.Debug.NextSaveTicket();
                            run.RequestStep(HumanCatalogueCaptureCommand.Capture + lookLabel + (saveBc7 ? HumanCatalogueCaptureCommand.Bc7 : string.Empty) +
                                HumanCatalogueCaptureCommand.CurrentProfile, saveTicket);
                        }
                    }
                    // Candidate S r4: the hover names why Save is disabled, or what happens after saving.
                    ItemTooltip(saveBlock ?? (view.ActionPending ? PendingNote : AfterSaveNote));
                    ImGui.SameLine();
                    using (ImRaii.Disabled(saveTicket != 0))
                    {
                        if (ImGui.Button("Close##save"))
                            ImGui.CloseCurrentPopup();
                    }
                    ItemTooltip(saveTicket != 0 ? SavingNote : "Closes this popup without saving.");
                    // BC7: Cancel, only while a BC7 save can still stop before its next texture.
                    if (saveTicket != 0 && run.CanCancelBc7)
                    {
                        ImGui.SameLine();
                        if (ImGui.Button("Cancel##save-bc7"))
                            run.CancelBc7();
                        ItemTooltip(Bc7CancelNote);
                    }
                    ImGui.PushTextWrapPos(0f);
                    if (saveTicket != 0)
                        ImGui.TextColored(Waiting, SavingNote);
                    // BC7: the current texture and the completed and total counts; no percentage and no estimate.
                    if (saveTicket != 0 && run.Bc7Progress is { } progress)
                        ImGui.TextColored(Waiting, $"Converting textures: {progress.Completed} of {progress.Total} done (now {progress.CurrentFile}).");
                    if (saveNotice is { } notice)
                        ImGui.TextColored(Waiting, notice);
                    ImGui.PopTextWrapPos();
                }
            }
        }
        closeSavePopup = false;
    }

    /// <summary>T-1: chooses the look just saved by its short id, and clears the search if it would hide it.</summary>
    private void Reveal(string? shortId, AppearanceDebugSnapshot view)
    {
        selectedId = shortId ?? string.Empty;
        renameText = null;
        deleteArmed = null;
        if (view.Entries.FirstOrDefault(entry => entry.ShortId.Length > 0 && entry.ShortId == selectedId) is { } saved &&
            !AppearanceListFilter.Matches(saved.Label, savedSearch))
            savedSearch = string.Empty;
    }

    private void DrawUpload(PluginConnection connection, HumanCatalogueRun run, AppearanceDebugSnapshot view,
        ServerConnectionState state)
    {
        ImGui.TextUnformatted(StepUpload);
        // UI 2: the local store may be listed while connected too.
        using (ImRaii.Disabled(view.ActionPending))
        {
            if (ImGui.Button("Load saved looks")) run.RequestStep("list");
        }
        // Live data root (design r6, section 3; Codex's review of 57aab98): after Scan/Refresh or a data root change the list
        // is read again through the same step, as soon as nothing else is queued or running. Review of 05f9fe1: marked as
        // done only once a list step has actually read the looks; refused (GPose, a loading screen, another step), it is
        // asked again silently, at most once a second, with nothing logged or shown.
        var listGeneration = connection.Storage.ListGeneration;
        // Grouped revision C5 (item 6): a data root change drops the chosen look and any rename or armed delete, so nothing
        // chosen at the old root is acted on at the new one.
        if (listGeneration != boundGeneration)
        {
            boundGeneration = listGeneration;
            if (listGeneration != 0)
            {
                selectedId = string.Empty;
                renameText = null;
                deleteArmed = null;
            }
        }
        if (listGeneration != listSeen && !run.QuietListOutstanding)
        {
            if (listAsked is { } asked && run.ListsDone != asked.Done)
            {
                listSeen = asked.Generation;
                listAsked = null;
            }
            else if (Environment.TickCount64 >= nextListTry)
            {
                nextListTry = Environment.TickCount64 + 1_000;
                var done = run.ListsDone;
                listAsked = run.RequestQuietList() ? (listGeneration, done) : null;
            }
        }
        ImGui.SameLine();
        ImGui.SetNextItemWidth(UiText.Scaled(240));
        ImGui.InputTextWithHint("##saved-search", "Search saved looks by name", ref savedSearch, 64);
        // T-1: a list of bounded height (it scrolls), filtered by the search; the choice is kept by short id.
        var shown = view.Entries.Where(entry => AppearanceListFilter.Matches(entry.Label, savedSearch)).ToArray();
        // C5 (items 4 and 6): an empty folder, no search results, or the counts; while the list after a data root change is
        // outstanding, no figure from the old root is shown.
        ImGui.TextDisabled(listGeneration != listSeen
            ? UiText.ListingNewRoot
            : UiText.ListLine("saved looks", view.Entries.Count, shown.Length, "Save a look... adds one; Load saved looks lists them again."));
        using (var list = ImRaii.Child("##saved-looks", new Vector2(-1, UiText.Scaled(150)), true))
        {
            if (list.Success)
            {
                foreach (var entry in shown)
                {
                    using var row = ImRaii.PushId(entry.ShortId.Length > 0 ? entry.ShortId : entry.Label);
                    if (ImGui.Selectable($"{entry.Label} ({entry.Files} files{(entry.HasProfile ? ", stored Customize+ profile" : ", no Customize+")})",
                            selectedId.Length > 0 && entry.ShortId == selectedId))
                    {
                        selectedId = entry.ShortId;
                        revealId = null;
                        renameText = null;
                        deleteArmed = null;
                    }
                }
            }
        }
        var chosen = selectedId.Length == 0 ? null : view.Entries.FirstOrDefault(entry => entry.ShortId == selectedId);
        // Candidate S: an armed delete or an open rename belongs to the look chosen when it started.
        if (chosen is null || chosen.ShortId != deleteArmed)
            deleteArmed = null;
        if (chosen is null)
            renameText = null;
        if (chosen is not null)
        {
            ImGui.PushTextWrapPos(0f);
            ImGui.TextUnformatted($"Chosen: {chosen.Label} ({chosen.ShortId})");
            ImGui.TextDisabled(chosen.HasProfile ? StoredProfileNote : NoStoredProfile);
            ImGui.PopTextWrapPos();
            DrawManage(run, view, chosen);
        }
        var uploadBlock = HumanUploadGate.Refusal(state, connection.Service.SelfUserId) is { } refusal ? "Upload & Publish: " + refusal + "."
            : !view.SharedAvailable ? "Upload & Publish: the human host is unavailable on this client."
            : chosen is null ? "Choose a saved look in the list (press Load saved looks first)."
            : null;
        using (ImRaii.Disabled(view.ActionPending || uploadBlock is not null))
        {
            // One action per press: the button stays disabled while any step is queued or running.
            // Candidate S: the stored profile goes with the look exactly when it has one; the step re-checks the entry.
            if (ImGui.Button("Upload & Publish") && chosen is not null)
                run.RequestStep("upload-publish " + chosen.Label + (chosen.HasProfile ? HumanCatalogueCaptureCommand.WithProfile : string.Empty));
        }
        // Candidate S r4: the hover names why Upload & Publish is disabled (connection, SyncReady, sign-in, host, choice), or what it does.
        ItemTooltip(view.ActionPending ? PendingNote : uploadBlock ?? UploadNote);
        // C5 (item 2): the action stays short; its long guidance is on the marker beside it.
        Info(UploadNote);
        // TP: while a run is going, its current stage (a bar during U3 only); when it ends, the existing "Last upload:" line.
        if (connection.HumanShared?.Upload is { } upload)
        {
            ImGui.PushTextWrapPos(0f);
            if (upload.Stage is { } stage)
            {
                ImGui.TextUnformatted(stage.Text);
                if (stage.Stage == HumanLookUploadStage.UploadingFiles && stage.FileFraction is { } fraction)
                    ImGui.ProgressBar((float)fraction, new Vector2(-1, 0), $"{(int)Math.Floor(fraction * 100)} %");
            }
            else if (upload.Last is { } last)
            {
                ImGui.TextUnformatted("Last upload: " + last);
            }
            ImGui.PopTextWrapPos();
        }
    }

    /// <summary>
    /// Candidate S: Rename (Save name or Enter; Cancel or Escape) and Delete
    /// saved look, then Confirm delete, for the chosen saved look. Each is one
    /// queued step; the store checks the name, the id and its admission again.
    /// </summary>
    private void DrawManage(HumanCatalogueRun run, AppearanceDebugSnapshot view, AppearanceDebugEntry chosen)
    {
        using var id = ImRaii.PushId("manage");
        using var disabled = ImRaii.Disabled(view.ActionPending);
        if (renameText is null)
        {
            if (ImGui.Button("Rename"))
            {
                renameText = chosen.Label;
                deleteArmed = null;
            }
            ItemTooltip(view.ActionPending ? PendingNote : RenameNote);
        }
        else
        {
            ImGui.SetNextItemWidth(UiText.Scaled(240));
            string text = renameText ?? chosen.Label;
            var entered = ImGui.InputText("New name", ref text, 64, ImGuiInputTextFlags.EnterReturnsTrue);
            renameText = text;
            var cancel = ImGui.IsItemFocused() && ImGui.IsKeyPressed(ImGuiKey.Escape);
            var refusal = HumanCatalogueLabel.Normalize(text, out var why) is null ? why ?? "Choose a valid name." : null;
            ImGui.SameLine();
            using (ImRaii.Disabled(refusal is not null))
            {
                if ((ImGui.Button("Save name") || entered) && refusal is null)
                {
                    run.RequestStep(HumanCatalogueManageCommand.Rename + chosen.Label + HumanCatalogueManageCommand.RenameSeparator + text.Trim());
                    renameText = null;
                    return;
                }
            }
            ImGui.SameLine();
            if (ImGui.Button("Cancel##rename") || cancel)
            {
                renameText = null;
                return;
            }
            if (refusal is not null)
                ImGui.TextColored(Waiting, refusal);
        }
        if (renameText is null)
            ImGui.SameLine();
        if (deleteArmed is null)
        {
            using (ImRaii.Disabled(chosen.ShortId.Length == 0))
            {
                if (ImGui.Button("Delete saved look"))
                {
                    deleteArmed = chosen.ShortId;
                    renameText = null;
                }
            }
            ItemTooltip(view.ActionPending ? PendingNote : chosen.ShortId.Length == 0 ? "Press Load saved looks again to delete this saved look." : DeleteNote);
        }
        else
        {
            if (ImGui.Button("Confirm delete"))
            {
                run.RequestStep(HumanCatalogueManageCommand.Delete + chosen.ShortId + " " + chosen.Label);
                deleteArmed = null;
                return;
            }
            ImGui.SameLine();
            if (ImGui.Button("Cancel##delete"))
                deleteArmed = null;
            ImGui.PushTextWrapPos(0f);
            ImGui.TextColored(Waiting, $"Delete \"{chosen.Label}\"? " + DeleteDisclosure);
            ImGui.PopTextWrapPos();
        }
    }

    /// <summary>Candidate S r4: the width every tooltip here wraps at, in font sizes.</summary>
    private const float TooltipWidthInFonts = 28f;

    /// <summary>Candidate S r4: a small info marker on the same line, with a word-wrapped tooltip.</summary>
    internal static void Info(string text)
    {
        ImGui.SameLine();
        InfoMarker();
        if (ImGui.IsItemHovered())
            Tooltip(text);
    }

    /// <summary>Candidate S r4: a small info marker on the same line, with a tooltip of headed, word-wrapped sections.</summary>
    private static void Info(params (string Heading, string Body)[] sections)
    {
        ImGui.SameLine();
        InfoMarker();
        if (!ImGui.IsItemHovered())
            return;
        ImGui.BeginTooltip();
        ImGui.PushTextWrapPos(ImGui.GetFontSize() * TooltipWidthInFonts);
        for (var index = 0; index < sections.Length; index++)
        {
            if (index > 0)
                ImGui.Spacing();
            ImGui.TextUnformatted(sections[index].Heading);
            ImGui.TextDisabled(sections[index].Body);
        }
        ImGui.PopTextWrapPos();
        ImGui.EndTooltip();
    }

    private static void InfoMarker()
    {
        using (ImRaii.PushFont(UiBuilder.IconFont))
            ImGui.TextDisabled(FontAwesomeIcon.InfoCircle.ToIconString());
    }

    /// <summary>Candidate S r4: the last item's word-wrapped tooltip, shown while it is disabled too.</summary>
    internal static void ItemTooltip(string text)
    {
        if (ImGui.IsItemHovered(ImGuiHoveredFlags.AllowWhenDisabled))
            Tooltip(text);
    }

    private static void Tooltip(string text)
    {
        ImGui.BeginTooltip();
        ImGui.PushTextWrapPos(ImGui.GetFontSize() * TooltipWidthInFonts);
        ImGui.TextUnformatted(text);
        ImGui.PopTextWrapPos();
        ImGui.EndTooltip();
    }
}
