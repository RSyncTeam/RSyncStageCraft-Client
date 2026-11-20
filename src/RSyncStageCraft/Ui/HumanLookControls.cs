#if RSC_DEVELOPMENT
using System.Numerics;
using Dalamud.Bindings.ImGui;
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
/// confirmed, and then chooses it for Actors; it never places. UI 2: Save includes your active Customize+
/// profile by default (read once; "without" stays selectable); Upload's
/// stored-profile choice is unchanged, off by default, and reads nothing in
/// Customize+. Nothing in Customize+ is changed at either step.
/// </summary>
internal sealed class HumanLookControls
{
    private static readonly Vector4 Waiting = new(0.95f, 0.8f, 0.35f, 1f);
    private static readonly Vector4 Bad = new(0.95f, 0.45f, 0.4f, 1f);

    private string lookLabel = "My human look";
    // UI 2: the active profile is included by default (owner request of 2026-11-18); "without" stays selectable.
    private bool lookProfile = true;
    private string entryLabel = string.Empty;
    private bool entryProfile;

    internal const string HumanLooksTitle = "Human looks";
    internal const string Intro =
        "A human look is your own character's modded appearance (Penumbra files and Glamourer state), optionally with a Customize+ profile. " +
        "It is the only kind of appearance that can be placed as a human actor in Actors.";
    internal const string StepSave = "1. Save your look on this client";
    internal const string StepUpload = "2. Upload & Publish a saved look";
    internal const string StepPublish = "3. Place it in Actors";
    internal const string StepPublishNote =
        "When Upload & Publish reports Ready in Actors, open Actors and press Place human here. Nothing is placed before that. " +
        "My appearances keeps Publish, Unpublish, Delete and Use in Actors for every look.";
    internal const string SaveNeedsIdle =
        "Save as human look waits until no human actor is shown or prepared on this client and no stored files are held.";
    internal const string LocalOnlyNote =
        "Saving and loading stay on this client, connected or not. Nothing is uploaded until you press Upload & Publish.";
    internal const string SaveWithoutProfile = "Save without Customize+";
    internal const string SaveWithProfile = "Include my active Customize+ profile";
    internal const string SaveWithoutProfileNote =
        "Only the Penumbra files and Glamourer state are saved. Customize+ is not read.";
    internal const string ProfileDisclosure =
        "Your active Customize+ profile is read once, when you press Save as human look, and stored with this saved look. " +
        "Nothing in Customize+ is changed. If you later Upload & Publish the look with this profile, the profile's proportions are shared with the group.";
    internal const string UploadWithoutProfile = "Upload without its stored profile";
    internal const string UploadWithProfile = "Include the stored Customize+ profile";
    internal const string NoStoredProfile = "This saved look has no stored Customize+ profile, so it uploads without one.";
    internal const string StoredProfileDisclosure =
        "The profile stored with this saved look when it was saved is uploaded, not your current Customize+ profile. Nothing in Customize+ is read or changed. " +
        "Upload & Publish shares the look, with this profile's proportions, with your private group.";
    internal const string UploadWithoutProfileNote =
        "The stored profile stays on this client and is not uploaded. Customize+ is not read.";
    internal const string UploadNote =
        "Uploads the selected saved look to My appearances and shares it with your private group (publishes it), with its stored Customize+ profile " +
        "only if you include it above. Your current Customize+ profile is never read. Publishing happens only after the upload is confirmed; " +
        "then the look is chosen in Actors. Placing stays a separate step.";
    internal const string AfterSaveNote = "After saving, press Load saved looks to list it.";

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
            ImGui.TextDisabled("An operation is queued or running. Wait for its result.");
        DrawProblems(view);

        ImGui.Spacing();
        DrawSave(run, view);
        ImGui.Spacing();
        DrawUpload(connection, run, view, state);
        ImGui.Spacing();
        ImGui.TextUnformatted(StepPublish);
        ImGui.TextDisabled(StepPublishNote);
        ImGui.Spacing();
        ImGui.Separator();
    }

    // Useful errors kept from the removed panel: a latched stop, and the last refusal or failure the runner logged.
    private static void DrawProblems(AppearanceDebugSnapshot view)
    {
        foreach (var stop in new[] { view.SharedStop, view.LocalStop })
        {
            if (stop is null)
                continue;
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
        ImGui.TextDisabled(LocalOnlyNote);
        ImGui.SetNextItemWidth(240);
        ImGui.InputText("Look label", ref lookLabel, 64);
        var validLook = HumanCatalogueLabel.Normalize(lookLabel, out var lookRefusal) is not null;
        // The default choice first: Include my active Customize+ profile, then Save without Customize+.
        if (ImGui.RadioButton(SaveWithProfile, lookProfile))
            lookProfile = true;
        ImGui.SameLine();
        if (ImGui.RadioButton(SaveWithoutProfile, !lookProfile))
            lookProfile = false;
        ImGui.PushTextWrapPos(0f);
        ImGui.TextDisabled(lookProfile ? ProfileDisclosure : SaveWithoutProfileNote);
        ImGui.PopTextWrapPos();
        // The runner keeps its own checks (game state, no human shown or prepared, no held files, the player re-checked).
        var saveBlock = view.LocalBusy || view.SharedBusy ? SaveNeedsIdle
            : !validLook ? lookRefusal ?? "Choose a valid label."
            : null;
        using (ImRaii.Disabled(view.ActionPending || saveBlock is not null))
        {
            if (ImGui.Button("Save as human look"))
                run.RequestStep("capture " + lookLabel + (lookProfile ? " with-customize+" : string.Empty));
        }
        ImGui.PushTextWrapPos(0f);
        ImGui.TextDisabled(saveBlock ?? AfterSaveNote);
        ImGui.PopTextWrapPos();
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
                    entryProfile = false;
                }
            }
            ImGui.EndCombo();
        }
        var chosen = view.Entries.FirstOrDefault(entry => entry.Label == entryLabel);
        if (chosen is not { HasProfile: true })
            entryProfile = false;
        if (chosen is { HasProfile: true })
        {
            if (ImGui.RadioButton(UploadWithoutProfile, !entryProfile))
                entryProfile = false;
            ImGui.SameLine();
            if (ImGui.RadioButton(UploadWithProfile, entryProfile))
                entryProfile = true;
            ImGui.PushTextWrapPos(0f);
            ImGui.TextDisabled(entryProfile ? StoredProfileDisclosure : UploadWithoutProfileNote);
            ImGui.PopTextWrapPos();
        }
        else if (chosen is not null)
        {
            ImGui.TextDisabled(NoStoredProfile);
        }
        var uploadBlock = HumanUploadGate.Refusal(state, connection.Service.SelfUserId) is { } refusal ? "Upload & Publish: " + refusal + "."
            : !view.SharedAvailable ? "Upload & Publish: the human host is unavailable on this client."
            : chosen is null ? "Choose a saved look (press Load saved looks first)."
            : null;
        using (ImRaii.Disabled(view.ActionPending || uploadBlock is not null))
        {
            // One action per press: the button stays disabled while any step is queued or running.
            if (ImGui.Button("Upload & Publish") && chosen is not null)
                run.RequestStep("upload-publish " + chosen.Label + (entryProfile ? " with-customize+" : string.Empty));
        }
        ImGui.PushTextWrapPos(0f);
        ImGui.TextDisabled(uploadBlock ?? UploadNote);
        if (connection.HumanShared?.LastUpload is { } last)
            ImGui.TextUnformatted("Last upload: " + last);
        ImGui.PopTextWrapPos();
    }
}
#endif
