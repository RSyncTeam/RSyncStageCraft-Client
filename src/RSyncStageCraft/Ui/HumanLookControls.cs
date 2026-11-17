#if RSC_DEVELOPMENT
using System.Numerics;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface.Utility.Raii;
using RSyncStageCraft.Core.Actors.Humans;
using RSyncStageCraft.Core.Connection;

namespace RSyncStageCraft.Ui;

/// <summary>
/// UI 1: the Appearances tab's human-look controls, separated from the removed
/// debug test panel with their behaviour unchanged. Save as human look and
/// Upload entry queue the same steps as before (and as the console); those
/// steps run their own checks again. Save captures your own character into
/// this client's local store while disconnected. Upload entry, connected at
/// SyncReady and signed in, uploads a saved look and sends no publication
/// edit. Neither one publishes. Customize+ is opt-in at both steps, off by
/// default. At Save the choice is your active profile, read once; at Upload it
/// is the saved look's stored profile, and nothing in Customize+ is read.
/// Nothing in Customize+ is changed at either step.
/// </summary>
internal sealed class HumanLookControls
{
    private static readonly Vector4 Waiting = new(0.95f, 0.8f, 0.35f, 1f);
    private static readonly Vector4 Bad = new(0.95f, 0.45f, 0.4f, 1f);

    private string lookLabel = "My human look";
    private bool lookProfile;
    private string entryLabel = string.Empty;
    private bool entryProfile;

    internal const string HumanLooksTitle = "Human looks";
    internal const string Intro =
        "A human look is your own character's modded appearance (Penumbra files and Glamourer state), optionally with a Customize+ profile. " +
        "It is the only kind of appearance that can be placed as a human actor in Actors.";
    internal const string StepSave = "1. Save your look on this client";
    internal const string StepUpload = "2. Upload a saved look";
    internal const string StepPublish = "3. Publish it and choose it for Actors";
    internal const string StepPublishNote =
        "An uploaded look is listed under My appearances. A new upload starts private; content that was already uploaded keeps its publication state. " +
        "If it is private, Publish it there; then press Use in Actors.";
    internal const string SaveNeedsDisconnected =
        "Save as human look reads your character only while no RSC server session is active or may start (the capture's existing rule): disconnect first.";
    internal const string SaveNeedsIdle =
        "Save as human look waits until no human actor is shown or prepared on this client and no stored files are held.";
    internal const string LoadBeforeConnecting =
        "Load saved looks reads this client's local store only while disconnected. After Save as human look, press it before you connect; the list stays shown.";
    internal const string SaveWithoutProfile = "Save without Customize+";
    internal const string SaveWithProfile = "Include my active Customize+ profile";
    internal const string SaveWithoutProfileNote =
        "Only the Penumbra files and Glamourer state are saved. Customize+ is not read.";
    internal const string ProfileDisclosure =
        "Your active Customize+ profile is read once, when you press Save as human look, and stored with this saved look. " +
        "Nothing in Customize+ is changed. If you later upload the look with this profile and publish it, the profile's proportions are shared with the group.";
    internal const string UploadWithoutProfile = "Upload without its stored profile";
    internal const string UploadWithProfile = "Include the stored Customize+ profile";
    internal const string NoStoredProfile = "This saved look has no stored Customize+ profile, so it uploads without one.";
    internal const string StoredProfileDisclosure =
        "The profile stored with this saved look when it was saved is uploaded, not your current Customize+ profile. Nothing in Customize+ is read or changed. " +
        "If you publish the look, the profile's proportions are shared with the group.";
    internal const string UploadWithoutProfileNote =
        "The stored profile stays on this client and is not uploaded. Customize+ is not read.";
    internal const string UploadNote =
        "Uploads the saved look to My appearances and sends no publication edit: a new entry starts private; an identical existing entry keeps its state.";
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
        var serverSessionPossible = state is not (ServerConnectionState.Disabled or ServerConnectionState.NotConfigured or
            ServerConnectionState.SignInRefused or ServerConnectionState.Stopped);
        if (view.ActionPending)
            ImGui.TextDisabled("An operation is queued or running. Wait for its result.");
        DrawProblems(view);

        ImGui.Spacing();
        DrawSave(run, view, serverSessionPossible);
        ImGui.Spacing();
        DrawUpload(connection, run, view, state, serverSessionPossible);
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

    private void DrawSave(HumanCatalogueRun run, AppearanceDebugSnapshot view, bool serverSessionPossible)
    {
        ImGui.TextUnformatted(StepSave);
        ImGui.SetNextItemWidth(240);
        ImGui.InputText("Look label", ref lookLabel, 64);
        var validLook = HumanCatalogueLabel.Normalize(lookLabel, out var lookRefusal) is not null;
        if (ImGui.RadioButton(SaveWithoutProfile, !lookProfile))
            lookProfile = false;
        ImGui.SameLine();
        if (ImGui.RadioButton(SaveWithProfile, lookProfile))
            lookProfile = true;
        ImGui.PushTextWrapPos(0f);
        ImGui.TextDisabled(lookProfile ? ProfileDisclosure : SaveWithoutProfileNote);
        ImGui.PopTextWrapPos();
        var saveBlock = serverSessionPossible ? SaveNeedsDisconnected
            : view.LocalBusy || view.SharedBusy ? SaveNeedsIdle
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
        ServerConnectionState state, bool serverSessionPossible)
    {
        ImGui.TextUnformatted(StepUpload);
        // The local store is listed only while disconnected (the list step's existing rule); the list stays shown after connecting.
        using (ImRaii.Disabled(view.ActionPending || serverSessionPossible))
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
        if (serverSessionPossible)
        {
            ImGui.PushTextWrapPos(0f);
            ImGui.TextDisabled(LoadBeforeConnecting);
            ImGui.PopTextWrapPos();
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
        var uploadBlock = HumanUploadGate.Refusal(state, connection.Service.SelfUserId) is { } refusal ? "Upload entry: " + refusal + "."
            : !view.SharedAvailable ? "Upload entry: the human host is unavailable on this client."
            : chosen is null ? "Choose a saved look (press Load saved looks while disconnected first)."
            : null;
        using (ImRaii.Disabled(view.ActionPending || uploadBlock is not null))
        {
            if (ImGui.Button("Upload entry") && chosen is not null)
                run.RequestStep("upload " + chosen.Label + (entryProfile ? " with-customize+" : string.Empty));
        }
        ImGui.PushTextWrapPos(0f);
        ImGui.TextDisabled(uploadBlock ?? UploadNote);
        if (connection.HumanShared?.LastUpload is { } last)
            ImGui.TextUnformatted("Last upload: " + last);
        ImGui.PopTextWrapPos();
    }
}
#endif
