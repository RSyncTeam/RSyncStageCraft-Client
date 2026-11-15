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
        // I1: Upload entry only uploads: the bundle stays private until Publish below in My appearances.
        ImGui.TextUnformatted("Human look (normal catalogue)");
        using (ImRaii.Disabled(view.ActionPending || uploadRefusal is not null || !view.SharedAvailable || !validLabel))
        {
            if (ImGui.Button("Upload entry")) Send(run, "upload");
        }
        if (uploadRefusal is not null)
            ImGui.TextDisabled("Upload entry: " + uploadRefusal + ".");
        else
            ImGui.TextWrapped("Upload entry uploads the selected entry as a private human look. Press Refresh in My appearances, then Publish it there; place it from Actors.");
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
