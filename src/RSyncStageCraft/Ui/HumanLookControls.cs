using System.Numerics;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface;
using Dalamud.Interface.Utility.Raii;
using RSyncStageCraft.Core.Actors.Humans;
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
/// stay visible in the panel.
/// </summary>
internal sealed class HumanLookControls
{
    private static readonly Vector4 Waiting = new(0.95f, 0.8f, 0.35f, 1f);
    private static readonly Vector4 Bad = new(0.95f, 0.45f, 0.4f, 1f);

    private string lookLabel = "My human look";
    private string entryLabel = string.Empty;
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
    internal const string AfterSaveNote = "After saving, press Load saved looks to list it.";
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
        ImGui.Spacing();
        ImGui.Separator();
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
        ImGui.SetNextItemWidth(240);
        ImGui.InputText("Look label", ref lookLabel, 64);
        var validLook = HumanCatalogueLabel.Normalize(lookLabel, out var lookRefusal) is not null;
        // Candidate S: no Customize+ choice; the step reads the current profile and stores it when there is one.
        Info((SaveReadsHeading, SaveReads), (SaveProfileHeading, SaveProfile), (SaveLimitsHeading, SaveLimits));
        // The runner keeps its own checks (game state, no human shown or prepared, no held files, the player re-checked).
        var saveBlock = view.SharedBusy ? SaveNeedsIdle
            : !validLook ? lookRefusal ?? "Choose a valid label."
            : null;
        using (ImRaii.Disabled(view.ActionPending || saveBlock is not null))
        {
            if (ImGui.Button("Save as human look"))
                run.RequestStep(HumanCatalogueCaptureCommand.Capture + lookLabel + HumanCatalogueCaptureCommand.CurrentProfile);
        }
        // Candidate S r4: the hover names why Save is disabled, or what to do after saving.
        ItemTooltip(view.ActionPending ? PendingNote : saveBlock ?? AfterSaveNote);
        // Candidate S: one explicit redraw request per press; the runner checks again and never captures after it.
        ImGui.SameLine();
        using (ImRaii.Disabled(view.ActionPending || view.SharedBusy))
        {
            if (ImGui.Button(RedrawLabel))
                run.RequestStep(HumanCatalogueManageCommand.Redraw);
        }
        ItemTooltip(view.ActionPending ? PendingNote
            : view.SharedBusy ? "Redraw my character waits until no human actor is shown or prepared on this client." : RedrawNote);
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
        ImGui.SameLine();
        ImGui.SetNextItemWidth(240);
        if (ImGui.BeginCombo("Saved look", entryLabel.Length > 0 ? entryLabel : "Choose a saved look"))
        {
            foreach (var entry in view.Entries)
            {
                if (ImGui.Selectable($"{entry.Label} ({entry.Files} files{(entry.HasProfile ? ", stored Customize+ profile" : ", no Customize+")})",
                        entryLabel == entry.Label))
                {
                    entryLabel = entry.Label;
                    renameText = null;
                    deleteArmed = null;
                }
            }
            ImGui.EndCombo();
        }
        var chosen = view.Entries.FirstOrDefault(entry => entry.Label == entryLabel);
        // Candidate S: an armed delete or an open rename belongs to the look chosen when it started.
        if (chosen is null || chosen.ShortId != deleteArmed)
            deleteArmed = null;
        if (chosen is null)
            renameText = null;
        if (chosen is not null)
        {
            ImGui.PushTextWrapPos(0f);
            ImGui.TextDisabled(chosen.HasProfile ? StoredProfileNote : NoStoredProfile);
            ImGui.PopTextWrapPos();
            DrawManage(run, view, chosen);
        }
        var uploadBlock = HumanUploadGate.Refusal(state, connection.Service.SelfUserId) is { } refusal ? "Upload & Publish: " + refusal + "."
            : !view.SharedAvailable ? "Upload & Publish: the human host is unavailable on this client."
            : chosen is null ? "Choose a saved look (press Load saved looks first)."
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
        if (connection.HumanShared?.LastUpload is { } last)
        {
            ImGui.PushTextWrapPos(0f);
            ImGui.TextUnformatted("Last upload: " + last);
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
            ImGui.SetNextItemWidth(240);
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
    private static void Info(string text)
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
    private static void ItemTooltip(string text)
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
