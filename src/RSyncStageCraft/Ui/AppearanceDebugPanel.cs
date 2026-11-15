#if RSC_DEVELOPMENT
using System.Numerics;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface.Utility.Raii;
using RSyncStageCraft.Core.Actors.Humans;
using RSyncStageCraft.Core.Connection;

namespace RSyncStageCraft.Ui;

/// <summary>Explicit buttons for the same queued HV-5/HV-6 operations as the console.</summary>
internal sealed class AppearanceDebugPanel
{
    private static readonly Vector4 Bad = new(0.95f, 0.45f, 0.4f, 1f);
    private bool ownerControls;
    private bool withProfile = true;
    private bool captureProfile;
    private string label = "Rsc One CP";
    private string captureLabel = "Rsc Two";
    // I1 r1: the normal Appearances human-look controls (Customize+ is opt-in, off by default: A3).
    private string lookLabel = "My human look";
    private bool lookProfile;
    private string entryLabel = string.Empty;
    private bool entryProfile;

    internal const string HumanLooksTitle = "Human looks (Debug)";
    internal const string SaveNeedsDisconnected =
        "Save as human look reads your character only while no RSC server session is active or may start (the capture's existing rule): disconnect first.";
    internal const string SaveNeedsIdle =
        "Save as human look waits until no human actor is shown or prepared on this client and no stored files are held.";
    internal const string LoadBeforeConnecting =
        "Load saved looks reads this client's local store only while disconnected. After Save as human look, press it before you connect; the list stays shown.";
    internal const string ProfileDisclosure =
        "If included, the profile's proportions are shared with the group when you publish the look. Only your own active profile is read, " +
        "once, on this press; nothing in Customize+ is changed.";
    internal const string StoredProfileDisclosure =
        "If included, the entry's stored profile's proportions are shared with the group when you publish the look. Nothing in Customize+ is read or changed.";

    /// <summary>
    /// I1 r1: the normal Appearances path for human looks, in two separate
    /// phases, each through the same queued steps as the console (their own
    /// checks run again there): Save as human look captures your own character
    /// into this client's local store while disconnected (the capture's
    /// eligibility rules), and Upload entry, connected at SyncReady and signed
    /// in, uploads a saved look with no publication edit (a new bundle starts
    /// private; an identical existing one keeps its state). Neither publishes;
    /// Appearances refreshes after an upload so Publish is offered there.
    /// </summary>
    internal void DrawHumanLooks(PluginConnection connection)
    {
        if (connection.HumanAppearanceDebug is not { } run)
            return;
        using var id = ImRaii.PushId("human-looks");
        ImGui.TextUnformatted(HumanLooksTitle);
        ImGui.TextWrapped("A human look is saved from your own character into this client's local store first, while disconnected. " +
            "Then, connected, Upload entry adds it to My appearances: a new entry starts private, and an identical entry that already exists keeps its state. " +
            "If the row is private, Publish it there to place it from Actors.");
        var view = run.Debug.Snapshot();
        var state = connection.Service.Status.State;
        var serverSessionPossible = state is not (ServerConnectionState.Disabled or ServerConnectionState.NotConfigured or
            ServerConnectionState.SignInRefused or ServerConnectionState.Stopped);
        if (view.ActionPending)
            ImGui.TextDisabled("An operation is queued or running. Wait for its result.");

        ImGui.Spacing();
        ImGui.SetNextItemWidth(240);
        ImGui.InputText("Look label", ref lookLabel, 64);
        var validLook = HumanCatalogueLabel.Normalize(lookLabel, out var lookRefusal) is not null;
        ImGui.Checkbox("Include my active Customize+ profile", ref lookProfile);
        if (lookProfile)
            ImGui.TextWrapped(ProfileDisclosure);
        var saveBlock = serverSessionPossible ? SaveNeedsDisconnected
            : view.LocalBusy || view.SharedBusy ? SaveNeedsIdle
            : !validLook ? lookRefusal ?? "Choose a valid label."
            : null;
        using (ImRaii.Disabled(view.ActionPending || saveBlock is not null))
        {
            if (ImGui.Button("Save as human look"))
                run.RequestStep("capture " + lookLabel + (lookProfile ? " with-customize+" : string.Empty));
        }
        if (saveBlock is not null)
            ImGui.TextDisabled(saveBlock);

        ImGui.Spacing();
        // Review r1, finding 1: the local store is listed only while disconnected (the list step's existing rule); the list stays shown after connecting.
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
                if (ImGui.Selectable($"{entry.Label} ({entry.Files} files{(entry.HasProfile ? ", stored Customize+" : string.Empty)})", entryLabel == entry.Label))
                {
                    entryLabel = entry.Label;
                    entryProfile = false;
                }
            }
            ImGui.EndCombo();
        }
        if (serverSessionPossible)
            ImGui.TextDisabled(LoadBeforeConnecting);
        var chosen = view.Entries.FirstOrDefault(entry => entry.Label == entryLabel);
        using (ImRaii.Disabled(chosen is not { HasProfile: true }))
            ImGui.Checkbox("Include the entry's stored Customize+ profile", ref entryProfile);
        if (chosen is not { HasProfile: true })
            entryProfile = false;
        if (entryProfile)
            ImGui.TextWrapped(StoredProfileDisclosure);
        var uploadBlock = HumanUploadGate.Refusal(state, connection.Service.SelfUserId) is { } refusal ? "Upload entry: " + refusal + "."
            : !view.SharedAvailable ? "Upload entry: the human host is unavailable on this client."
            : chosen is null ? "Choose a saved look (press Load saved looks while disconnected first)."
            : null;
        using (ImRaii.Disabled(view.ActionPending || uploadBlock is not null))
        {
            if (ImGui.Button("Upload entry") && chosen is not null)
                run.RequestStep("upload " + chosen.Label + (entryProfile ? " with-customize+" : string.Empty));
        }
        if (uploadBlock is not null)
            ImGui.TextDisabled(uploadBlock);
        else
            ImGui.TextDisabled("Uploads the saved look to My appearances and sends no publication edit: a new entry starts private; an identical existing entry keeps its state.");
        if (connection.HumanShared?.LastUpload is { } last)
            ImGui.TextWrapped("Last upload: " + last);
        ImGui.Spacing();
        ImGui.Separator();
    }

    internal void Draw(PluginConnection connection)
    {
        if (connection.HumanAppearanceDebug is not { } run)
            return;
        using var id = ImRaii.PushId("human-appearance-debug");
        ImGui.TextUnformatted("Human appearance test (Debug)");
        run.Debug.RequestStatus();
        var view = run.Debug.Snapshot();
        var connectionState = connection.Service.Status.State;
        var signedIn = connection.Service.SelfUserId is not null && connectionState is ServerConnectionState.SyncReady or ServerConnectionState.Syncing;
        var serverSessionPossible = connectionState is not (ServerConnectionState.Disabled or ServerConnectionState.NotConfigured or
            ServerConnectionState.SignInRefused or ServerConnectionState.Stopped);
        ImGui.TextWrapped("Connection: " + connection.Service.Status.State);
        ImGui.TextWrapped(view.SharedStatus);
        if (view.LastProblem is { } problem)
        {
            ImGui.TextColored(Bad, "Last refusal or failure:");
            ImGui.TextWrapped(problem);
        }
        if (view.SharedStop is { } sharedStop)
        {
            ImGui.TextColored(Bad, "Shared actor STOP:");
            ImGui.TextWrapped(sharedStop);
            ImGui.TextWrapped("This run is stopped. Preserve the report and follow the test's cleanup instructions; no retry is offered here.");
        }
        if (view.FirstStop is { } first)
        {
            ImGui.TextColored(Bad, $"First STOP ({first.Time:HH:mm:ss} UTC):");
            ImGui.TextWrapped(first.Text);
        }
        if (ImGui.Button("Copy test report"))
            ImGui.SetClipboardText(AppearanceDebugState.Report(view, connection.Service.Status.State.ToString()));
        ImGui.SameLine();
        using (ImRaii.Disabled(view.ActionPending || !view.SharedAvailable))
        {
            if (ImGui.Button("Log shared status")) run.RequestStep("shared-status");
        }
        if (view.ActionPending)
            ImGui.TextDisabled("An operation is queued or running. Wait for its result.");

        ImGui.Spacing();
        if (ImGui.RadioButton("Receiver (B)", !ownerControls)) ownerControls = false;
        ImGui.SameLine();
        if (ImGui.RadioButton("Owner (A)", ownerControls)) ownerControls = true;
        if (!ownerControls)
            ImGui.TextWrapped("B receives the shared actor automatically. You do not need a local catalogue entry or a command. Watch the state above and inspect the actor when it becomes visible.");
        else
            DrawOwner(run, view, signedIn, serverSessionPossible,
                HumanUploadGate.Refusal(connectionState, connection.Service.SelfUserId));

        if (ImGui.CollapsingHeader("Recent test events"))
        {
            using var child = ImRaii.Child("events", new Vector2(-1, 180), true);
            if (child.Success)
                foreach (var line in view.Lines)
                    ImGui.TextWrapped($"{line.Time:HH:mm:ss} UTC  {line.Text}");
        }
        ImGui.Spacing();
        ImGui.Separator();
        ImGui.Spacing();
    }

    private void DrawOwner(HumanCatalogueRun run, AppearanceDebugSnapshot view, bool signedIn, bool serverSessionPossible, string? uploadRefusal)
    {
        using (ImRaii.Disabled(view.ActionPending))
        {
            if (ImGui.Button("Load local catalogue")) run.RequestStep("list");
        }
        if (ImGui.BeginCombo("Saved entry", label))
        {
            foreach (var entry in view.Entries)
            {
                if (ImGui.Selectable($"{entry.Label} ({entry.Files} files{(entry.HasProfile ? ", Customize+" : string.Empty)})", label == entry.Label))
                {
                    label = entry.Label;
                    withProfile = entry.HasProfile;
                }
            }
            ImGui.EndCombo();
        }
        ImGui.InputText("Entry label", ref label, 64);
        var validLabel = HumanCatalogueLabel.Normalize(label, out var labelRefusal) is not null;
        if (!validLabel) ImGui.TextWrapped(labelRefusal ?? "Choose a valid catalogue label.");
        ImGui.Checkbox("Include the entry's stored Customize+ profile", ref withProfile);
        ImGui.TextWrapped("Sharing uploads the selected stored entry and its included profile. File count and total blob count differ because the package also includes appearance metadata.");
        // I1 r1: Upload entry moved to Human looks in Appearances (one button for the one upload path).
        ImGui.TextDisabled(uploadRefusal is null
            ? "To add a saved look to My appearances, use Upload entry under Human looks below."
            : "Upload entry (under Human looks below): " + uploadRefusal + ".");
        if (!signedIn)
            ImGui.TextDisabled("Connect to the test server to share or control a shared actor.");
        using (ImRaii.Disabled(view.ActionPending || !signedIn || !view.SharedAvailable))
        {
            using (ImRaii.Disabled(!validLabel))
            {
                if (ImGui.Button("Share entry")) Send(run, "share");
                ImGui.SameLine();
                using (ImRaii.Disabled(view.SharedBusy || view.LocalBusy || view.SharedStop is not null))
                {
                    if (ImGui.Button("Place shared actor")) Send(run, "place-shared");
                }
            }
            if (ImGui.Button("Move shared actor here")) run.RequestStep("move-shared");
            ImGui.SameLine();
            if (ImGui.Button("Remove shared actor")) run.RequestStep("remove-shared");
            using (ImRaii.Disabled(!validLabel))
            {
                if (ImGui.Button("Unshare entry")) Send(run, "unshare");
            }
        }
        ImGui.TextWrapped("Use Remove shared actor before Unshare entry. These buttons use the existing ownership and cleanup checks.");

        if (!ImGui.CollapsingHeader("Local simulation (disconnected)")) return;
        ImGui.TextWrapped(view.LocalStatus);
        if (view.LocalStop is { } stop)
        {
            ImGui.TextColored(Bad, "Local actor STOP:");
            ImGui.TextWrapped(stop);
        }
        using (ImRaii.Disabled(view.ActionPending))
        {
            if (ImGui.Button("Remove local actor")) run.RequestStep("remove");
        }
        ImGui.TextWrapped("Local simulation uses the existing disconnected-state checks. Capture reads your character and stores a new local entry; it does not upload it.");
        ImGui.InputText("New capture label", ref captureLabel, 64);
        var validCapture = HumanCatalogueLabel.Normalize(captureLabel, out var captureRefusal) is not null;
        if (!validCapture) ImGui.TextWrapped(captureRefusal ?? "Choose a valid capture label.");
        ImGui.Checkbox("Capture my active Customize+ profile", ref captureProfile);
        using (ImRaii.Disabled(view.ActionPending || serverSessionPossible || view.LocalBusy || view.SharedBusy))
        {
            using (ImRaii.Disabled(!validCapture))
            {
                if (ImGui.Button("Capture current look"))
                    run.RequestStep("capture " + captureLabel + (captureProfile ? " with-customize+" : string.Empty));
            }
            using (ImRaii.Disabled(view.LocalStop is not null || !validLabel))
            {
                if (ImGui.Button("Spawn saved look locally")) run.RequestStep("spawn " + label);
                ImGui.SameLine();
                if (ImGui.Button("Spawn at test scale")) run.RequestStep("spawn-test-scale " + label);
            }
        }
    }

    private void Send(HumanCatalogueRun run, string action) =>
        run.RequestStep(action + " " + label + (withProfile ? " with-customize+" : string.Empty));
}
#endif
