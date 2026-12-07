using System.Numerics;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface;
using Dalamud.Interface.Utility.Raii;
using Dalamud.Interface.Windowing;
using Dalamud.Plugin;
using Dalamud.Plugin.Services;
using RSyncStageCraft.Adapters;
using RSyncStageCraft.Core.Dependencies;
using RSyncStageCraft.Core.Connection;
using RSyncStageCraft.Core.Diagnostics;
using RSyncStageCraft.Core.Location;

namespace RSyncStageCraft.Ui;

internal sealed class PluginUi : IDisposable
{
    private readonly IDalamudPluginInterface pluginInterface;
    private readonly IUiBuilder uiBuilder;
    private readonly WindowSystem windows = new("RSyncStageCraft");
    private readonly PluginMainWindow mainWindow;
    private readonly MainWindowNavigation navigation;
    private readonly ActorWindow actorWindow;
    private readonly FurnitureWindow furnitureWindow;
    private readonly FurnitureGizmoOverlay gizmoOverlay;
    // I1: the human actors' gizmo.
    private readonly HumanGizmoOverlay humanGizmoOverlay;
    private readonly FurnitureLoadingIndicator loadingIndicator;
    // OC (design r2, section 3): the one selection, the floating Object controls window and the windows' rectangles.
    private readonly SelectionCoordinator selection;
    private readonly ObjectControlsWindow objectControls;
    private readonly RscWindowTracker windowTracker = new();
    // Storage UI r1: Settings, Storage's folder picker, drawn last in each frame, outside every RSC window.
    private readonly StorageFolderPicker folderPicker = StorageFolderPicker.ForThisPc();
    private bool pressClaimed;
    // OC: how many frames each RSC window has been open (its first frames claim the viewport until it is drawn).
    private int mainOpenFrames;
    private int objectControlsOpenFrames;
    private readonly DependencyChangeRefreshGate dependencyChanges;
    private readonly PluginConnection connection;
    private readonly Func<ClientPlace?> location;
    private int disposed;

    internal PluginUi(
        IDalamudPluginInterface pluginInterface,
        DependencyRegistry dependencies,
        RuntimeObservationTrace observations,
        PluginConnection connection,
        ITextureProvider textures,
        Func<ClientPlace?> location,
        Func<PlayerPose?> pose,
        Action<string>? log = null)
    {
        ArgumentNullException.ThrowIfNull(pluginInterface);
        ArgumentNullException.ThrowIfNull(dependencies);
        ArgumentNullException.ThrowIfNull(observations);
        ArgumentNullException.ThrowIfNull(connection);
        ArgumentNullException.ThrowIfNull(textures);
        ArgumentNullException.ThrowIfNull(location);
        ArgumentNullException.ThrowIfNull(pose);

        this.pluginInterface = pluginInterface;
        this.connection = connection;
        this.location = location;
        uiBuilder = pluginInterface.UiBuilder;
        var status = new PluginStatusModel(
            dependencies,
            observations,
            () => DalamudOptionalHostMetadataProbe.Observe(pluginInterface),
            log);
        // OC (design r2, 3.2): every select goes through the coordinator, which routes by kind and clears the other gizmo.
        selection = new SelectionCoordinator(new ConnectionSelectionTargets(connection, location));
        navigation = new MainWindowNavigation(selection.Select);
        // OC (3.4): Object controls draws the furniture and actor tabs' editors; the tabs and Scene here draw their lists.
        furnitureWindow = new FurnitureWindow(connection, new FurnitureIcons(textures), location, pose, selection);
        actorWindow = new ActorWindow(connection, location, pose, selection);
        mainWindow = new PluginMainWindow(
            status,
            connection,
            location,
            navigation,
            new SceneHereTab(connection, location, navigation, selection),
            furnitureWindow,
            actorWindow,
            new AppearanceWindow(connection, log),
            windowTracker,
            folderPicker);
        objectControls = new ObjectControlsWindow(connection, selection, actorWindow, furnitureWindow, navigation, OpenMain, windowTracker);
        // Written only on a selection change (a per-frame write would undo Dalamud's Esc close).
        selection.Attach(open => objectControls.IsOpen = open, objectControls.BringToFront);
        // OC-1: the gizmos follow Object controls, not the main window; the input claim is fixed before they draw.
        gizmoOverlay = new FurnitureGizmoOverlay(connection, () => objectControls.GizmoShown, () => pressClaimed);
        humanGizmoOverlay = new HumanGizmoOverlay(connection, () => objectControls.GizmoShown, () => pressClaimed);
        loadingIndicator = new FurnitureLoadingIndicator(connection, location);
        dependencyChanges = new DependencyChangeRefreshGate(observations);
        windows.AddWindow(mainWindow);
        // After the main window, so a tab's "Editing in Object controls" decision is made first in each frame.
        windows.AddWindow(objectControls);

        try
        {
            uiBuilder.Draw += Draw;
            uiBuilder.OpenMainUi += OpenMain;
            uiBuilder.OpenConfigUi += OpenConfig;
            pluginInterface.ActivePluginsChanged += OnActivePluginsChanged;
        }
        catch
        {
            pluginInterface.ActivePluginsChanged -= OnActivePluginsChanged;
            uiBuilder.OpenConfigUi -= OpenConfig;
            uiBuilder.OpenMainUi -= OpenMain;
            uiBuilder.Draw -= Draw;
            windows.RemoveAllWindows();
            throw;
        }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref disposed, 1) != 0)
            return;

        // Close UI admission before the observational dependency adapters are
        // disposed. No later draw can probe a registry whose lifetime ended.
        pluginInterface.ActivePluginsChanged -= OnActivePluginsChanged;
        uiBuilder.OpenConfigUi -= OpenConfig;
        uiBuilder.OpenMainUi -= OpenMain;
        uiBuilder.Draw -= Draw;
        windows.RemoveAllWindows();
        // Storage UI r1: an open folder picker is closed and its result dropped; it never opens again.
        folderPicker.Dispose();
        // UI 3 r1: an unfinished field edit is dropped, never committed, on unload.
        furnitureWindow.DiscardEdits();
        actorWindow.DiscardEdits();
        connection.History.Clear();
    }

    private void Draw()
    {
        if (Volatile.Read(ref disposed) != 0)
            return;

        if (dependencyChanges.TryConsume())
            mainWindow.Refresh();
        // OC: the windows' rectangles and handles from the last frame are kept for this frame's claim and placement.
        windowTracker.BeginFrame();
        // OC (design r2, 3.3a): the per-frame checks run here, before any window, whether or not the main window is open.
        // 1. UI 3 r1: a scene, connection or session change clears the history; then any of this
        // client's history that another change made stale is dropped (nothing is sent for either).
        connection.History.ObserveContext(connection.Service.SessionSerial, location()?.Scene);
        connection.History.Observe(connection.Current, connection.EditInFlight);
        // 2. OC (3.2): a selection that is no longer here (by its kind's rule) is dropped, which closes Object controls.
        selection.ObserveHere();
        // 3. UI 2 r1: Confirm delete is disarmed by any selection change, whichever editor (if any) is drawn.
        // UI 3 r1: the same per-frame observation cancels an open field edit before any commit.
        actorWindow.ObserveSelection();
        // UI 3: the furniture and light Confirm delete, by the same rule.
        furnitureWindow.ObserveSelection();
        // 4. OC (3.3): Object controls' rectangle for this frame, then the input claim the overlays apply.
        objectControls.Prepare();
        pressClaimed = ClaimPress();
        // 5. The overlays.
        try
        {
            gizmoOverlay.Draw();
        }
        catch (Exception)
        {
            // The overlay must never take the plugin's windows down with it.
            connection.Gizmo.Cancel("The gizmo hit an error; the move was discarded.");
        }
        try
        {
            humanGizmoOverlay.Draw();
        }
        catch (Exception)
        {
            // Never take the plugin's windows down; a drag in progress is discarded (nothing is sent).
            humanGizmoOverlay.Cancel("The gizmo hit an error; the move was discarded.");
        }
        try
        {
            loadingIndicator.Draw();
        }
        catch (Exception)
        {
            // Display only; never take the plugin's windows down with it.
        }
        // 6. The main window if it is open, then Object controls.
        windows.Draw();
        // 7. Codex's candidate review, finding 2: a window Dalamud began but did not draw (collapsed) is kept as its
        // title bar for the next frame's claim. Only an open window: Dalamud's fade-out after a close begins the same
        // ImGui window for a few frames, and that stand-in is not a live RSC window.
        windowTracker.ObserveBegun(RscWindowTracker.Main,
            mainWindow.IsOpen ? ImGuiWindowState.BegunThisFrame(mainWindow.WindowName) : null);
        windowTracker.ObserveBegun(RscWindowTracker.ObjectControls,
            objectControls.IsOpen ? ImGuiWindowState.BegunThisFrame(objectControls.WindowName) : null);
        // 8. Storage UI r2: the folder picker last, at the top level (outside every ImGui scope). It reads folders only
        // before its window begins or after it ends, closes itself (dropping a result not taken) when Settings, Storage was
        // not drawn this frame, and closes every scope it opens whatever happens inside (StorageFolderPicker).
        folderPicker.Draw();
    }

    /// <summary>
    /// OC (design r2, 3.3, Codex finding 1): whether this frame's left press
    /// is claimed by RSC's windows: inside Object controls' rectangle for
    /// this frame or last frame (with a margin), inside another RSC window's
    /// rectangle last frame, over an RSC window or its popup (ImGui's hovered
    /// window by its popup tree root), with an RSC item active, with an RSC
    /// popup open, or in a frame an RSC window opens. The overlays and the
    /// loading indicator are not <c>WindowSystem</c> windows and never claim.
    /// </summary>
    private bool ClaimPress()
    {
        mainOpenFrames = mainWindow.IsOpen ? mainOpenFrames + 1 : 0;
        objectControlsOpenFrames = objectControls.IsOpen ? objectControlsOpenFrames + 1 : 0;
        if (!ImGuiWindowState.Pressed())
            return false;
        // Storage UI r1: while the folder picker is open, every press is RSC's (the picker is not a tracked window).
        if (StorageFolderPicker.ClaimsPress(folderPicker.IsOpen, pressed: true))
            return true;
        var handles = windowTracker.LastHandles;
        // A window opened through Dalamud's menu can appear a frame after IsOpen is set, so the first frames of an
        // opening claim the whole viewport; a collapsed one is recorded as its title bar after the windows, so it
        // claims that rectangle afterwards, never the whole viewport.
        var firstFrame = GizmoInputClaim.Opening(mainOpenFrames, windowTracker.DrawnLast(RscWindowTracker.Main)) ||
            GizmoInputClaim.Opening(objectControlsOpenFrames, windowTracker.DrawnLast(RscWindowTracker.ObjectControls));
        return GizmoInputClaim.Claimed(new GizmoClaimInputs(
            true,
            ImGuiWindowState.Mouse(),
            ImGuiWindowState.Hovered(handles),
            ImGuiWindowState.ItemActive(handles),
            ImGuiWindowState.PopupOpen(handles),
            firstFrame,
            objectControls.IsOpen ? objectControls.PreparedRect : null,
            windowTracker.LastRect(RscWindowTracker.ObjectControls),
            windowTracker.LastRectsExcept(RscWindowTracker.ObjectControls)));
    }

    private void OnActivePluginsChanged(IActivePluginsChangedEventArgs args)
    {
        if (Volatile.Read(ref disposed) != 0)
            return;

        try
        {
            dependencyChanges.Observe(
                args.Kind.ToString(),
                args.AffectedInternalNames);
        }
        catch
        {
            dependencyChanges.ObserveUnreadable();
        }
        connection.DependenciesChanged();
    }

    /// <summary>Dalamud "Open": the main window on its last tab.</summary>
    private void OpenMain()
    {
        if (Volatile.Read(ref disposed) != 0)
            return;

        // Loading the plugin remains probe-free. Opening the main window or
        // explicitly refreshing the plugin status is the user-owned
        // observation point.
        mainWindow.Refresh();
        mainWindow.IsOpen = true;
        mainWindow.BringToFront();
    }

    /// <summary>Dalamud "Settings": the main window on the Settings tab.</summary>
    private void OpenConfig()
    {
        if (Volatile.Read(ref disposed) != 0)
            return;

        navigation.OpenSettings();
        OpenMain();
    }

    /// <summary>
    /// The one main window: the status strip, at most one banner, and
    /// the five tabs (<see cref="PluginNavigation"/>). It keeps the old status
    /// window's ImGui ID, so its saved position and size still apply.
    /// </summary>
    private sealed class PluginMainWindow : Window
    {
        private static readonly Vector4 Good = new(0.45f, 0.85f, 0.45f, 1f);
        private static readonly Vector4 Waiting = new(0.95f, 0.8f, 0.35f, 1f);
        private static readonly Vector4 Bad = new(0.95f, 0.45f, 0.4f, 1f);
        private readonly PluginStatusModel status;
        private readonly PluginConnection connection;
        private readonly Func<ClientPlace?> location;
        private readonly MainWindowNavigation navigation;
        private readonly SceneHereTab sceneHere;
        private readonly FurnitureWindow furniture;
        private readonly ActorWindow actors;
        private readonly AppearanceWindow appearances;
        private readonly RscWindowTracker tracker;
        // T-1: Settings, Storage (local storage only; the server's is shown in Appearances).
        private readonly StorageSection storage;
        private string endpointDraft;
        private string keyDraft = string.Empty;
        private string? saveMessage;
        private bool scrubHovered;

        internal PluginMainWindow(
            PluginStatusModel status,
            PluginConnection connection,
            Func<ClientPlace?> location,
            MainWindowNavigation navigation,
            SceneHereTab sceneHere,
            FurnitureWindow furniture,
            ActorWindow actors,
            AppearanceWindow appearances,
            RscWindowTracker tracker,
            StorageFolderPicker folderPicker)
            : base("RSyncStageCraft###RSyncStageCraftStatus")
        {
            this.status = status;
            this.connection = connection;
            this.location = location;
            this.navigation = navigation;
            this.sceneHere = sceneHere;
            this.furniture = furniture;
            this.actors = actors;
            this.appearances = appearances;
            this.tracker = tracker;
            storage = new StorageSection(folderPicker);
            endpointDraft = connection.Configuration.ServerEndpoint;
            SizeConstraints = new WindowSizeConstraints
            {
                MinimumSize = new Vector2(560, 600),
                MaximumSize = new Vector2(1400, 1800),
            };
        }

        internal void Refresh() => status.Refresh();

        public override void OnOpen()
        {
            base.OnOpen();
            // Not when "Settings" is about to show another tab.
            if (navigation.Current == MainTab.Appearances && navigation.Requested is null or MainTab.Appearances)
                appearances.Entered();
        }

        /// <summary>
        /// Closing the window drops a pending "Open in its tab" request and does
        /// what closing the Appearances window did. OC-1: the selection is kept,
        /// so Object controls, its editor and the gizmo stay on the object.
        /// </summary>
        public override void OnClose()
        {
            navigation.Closed();
            appearances.MainWindowClosed();
            base.OnClose();
        }

        public override void Draw()
        {
            // OC: this window's rectangle and handle, for the next frame's input claim.
            tracker.Record(RscWindowTracker.Main, ImGuiWindowState.CurrentWindow(), ImGui.GetWindowPos(), ImGui.GetWindowSize());
            appearances.ProcessCompletions();
            var current = connection.Service.Status;
            var here = location();
            DrawStatusStrip(current, here);
            DrawBanner(current, here?.Scene is not null);
            ImGui.Spacing();

            // The mouse wheel steps a hovered scrub field; the tab content must
            // not scroll with it at the same time (applies from the next frame).
            var contentFlags = scrubHovered ? ImGuiWindowFlags.NoScrollWithMouse : ImGuiWindowFlags.None;
            ScrubControls.BeginFrame();
            try
            {
                using var bar = ImRaii.TabBar("##rsc-main-tabs");
                if (!bar.Success)
                    return;
                foreach (var (label, tab) in PluginNavigation.Tabs)
                {
                    var flags = navigation.Requested == tab ? ImGuiTabItemFlags.SetSelected : ImGuiTabItemFlags.None;
                    using var item = ImRaii.TabItem(label, flags);
                    if (!item.Success)
                        continue;
                    if (navigation.ObserveActive(tab) && tab == MainTab.Appearances)
                        appearances.Entered();
                    using var content = ImRaii.Child("##rsc-tab-content", new Vector2(-1, -1), false, contentFlags);
                    if (content.Success)
                        DrawTab(tab);
                }
            }
            finally
            {
                scrubHovered = ScrubControls.AnyHovered;
            }
        }

        private void DrawTab(MainTab tab)
        {
            switch (tab)
            {
                case MainTab.SceneHere:
                    sceneHere.Draw();
                    break;
                case MainTab.FurnitureAndLights:
                    furniture.Draw();
                    break;
                case MainTab.Actors:
                    actors.Draw();
                    break;
                case MainTab.Appearances:
                    appearances.Draw();
                    break;
                case MainTab.Settings:
                    DrawSettings();
                    break;
            }
        }

        // ---- Status strip and banner -------------------------------------

        private void DrawStatusStrip(ServerConnectionStatus current, ClientPlace? here)
        {
            using (ImRaii.PushFont(UiBuilder.IconFont))
                ImGui.TextColored(ColorFor(current.State), FontAwesomeIcon.Circle.ToIconString());
            ImGui.SameLine();
            var parts = new List<string>(4) { StatusStrip.StateName(current.State) };
            if (StatusStrip.Host(connection.Configuration.ServerEndpoint) is { } host)
                parts.Add(host);
            if (StatusStrip.SyncName(current.State) is { } sync)
                parts.Add(sync);
            if (here is not null)
                parts.Add(PlaceLabels.Short(here.Location.DescribeLines(here.Names)));
            ImGui.TextWrapped(string.Join(" · ", parts));
            if (StatusStrip.SecondLine(current, DateTimeOffset.UtcNow) is { } second)
                ImGui.TextDisabled(second);
        }

        private void DrawBanner(ServerConnectionStatus current, bool locationKnown)
        {
            if (MainBanner.For(current, locationKnown) is not { } banner)
                return;
            ImGui.Spacing();
            ImGui.TextColored(banner.Action == BannerAction.None ? Waiting : Bad, banner.Text);
            if (banner.Action == BannerAction.None)
                return;
            ImGui.SameLine();
            if (!ImGui.Button($"{MainBanner.Label(banner.Action)}##rsc-banner"))
                return;
            switch (banner.Action)
            {
                case BannerAction.OpenSettings:
                    navigation.Request(MainTab.Settings);
                    break;
                case BannerAction.Connect:
                    connection.SetEnabled(true);
                    break;
                case BannerAction.Reconnect:
                    connection.Reconnect();
                    break;
            }
        }

        // ---- Settings ------------------------------------------------------

        internal const string CopyDiagnosticIdLabel = "Copy diagnostic id##about-run-id";
        internal const string CopyDiagnosticIdNote =
            "Copies this load's diagnostic id, for a problem report. It names this plugin load only, not you or your PC.";

        private void DrawSettings()
        {
            // Exactly the sections in PluginNavigation; Release has no Development section.
            foreach (var (label, section) in PluginNavigation.SettingsSections)
            {
                var open = section is SettingsSection.Server or SettingsSection.About
                    ? ImGuiTreeNodeFlags.DefaultOpen
                    : ImGuiTreeNodeFlags.None;
                if (!ImGui.CollapsingHeader(label, open))
                    continue;
                switch (section)
                {
                    case SettingsSection.Server:
                        DrawServer();
                        break;
                    case SettingsSection.Plugins:
                        DrawDependencies();
                        break;
                    case SettingsSection.LocationDetails:
                        DrawLocation();
                        break;
                    case SettingsSection.Storage:
                        storage.Draw(connection);
                        break;
                    case SettingsSection.About:
                        foreach (var line in AboutLines.For(typeof(PluginUi).Assembly.GetName().Version))
                            ImGui.TextUnformatted(line);
                        // C2 (D2): the run id is no longer logged at the default level; it is copied here when a report needs it.
                        if (status.RunId is { } runId)
                        {
                            if (ImGui.Button(CopyDiagnosticIdLabel))
                                ImGui.SetClipboardText(runId.ToString("N"));
                            HumanLookControls.ItemTooltip(CopyDiagnosticIdNote);
                        }
                        break;
                }
                ImGui.Spacing();
            }
        }

        private void DrawServer()
        {
            ImGui.SetNextItemWidth(360);
            ImGui.InputText("Address", ref endpointDraft, 256);
            ImGui.SetNextItemWidth(360);
            ImGui.InputText("Access key", ref keyDraft, 256, ImGuiInputTextFlags.Password);
            ImGui.TextDisabled(connection.HasStoredKey
                ? "A key is saved. Leave the field empty to keep it."
                : "Paste the access key you were given.");
            if (ImGui.Button("Save"))
            {
                saveMessage = connection.SaveSettings(endpointDraft, keyDraft)
                    ? "Saved."
                    : ConnectionText.KeyNotStoredSecurely;
                keyDraft = string.Empty;
            }
            ImGui.SameLine();
            if (connection.Configuration.ConnectEnabled)
            {
                if (ImGui.Button("Disconnect"))
                    connection.SetEnabled(false);
                ImGui.SameLine();
                if (ImGui.Button("Reconnect"))
                    connection.Reconnect();
            }
            else if (ImGui.Button("Connect"))
            {
                connection.SetEnabled(true);
            }
            if (connection.HasStoredKey)
            {
                ImGui.SameLine();
                if (ImGui.Button("Forget key"))
                {
                    saveMessage = connection.ForgetKey()
                        ? "Key removed."
                        : $"The key is forgotten for now, but its saved file could not be deleted and " +
                          $"will load again next time. Close the game and delete {ProtectedAccessKeyStore.FileName} " +
                          "in the plugin's config folder.";
                }
            }
            if (saveMessage is not null)
                ImGui.TextWrapped(saveMessage);

            var current = connection.Service.Status;
            if (current.IsConnected)
                ImGui.TextUnformatted($"Objects held from the server: {current.HeldObjects}");
        }

        private void DrawLocation()
        {
            ImGui.TextUnformatted("Location (read from your game client only)");
            if (location() is not { } here)
            {
                ImGui.TextWrapped("Not available (not logged in).");
                return;
            }
            var lines = here.Location.DescribeLines(here.Names);
            for (var index = 0; index < lines.Count; index++)
            {
                // The last line is the raw IDs, which are what scenes match on.
                if (index == lines.Count - 1)
                    ImGui.TextDisabled(lines[index]);
                else
                    ImGui.TextWrapped(lines[index]);
            }
        }

        private void DrawDependencies()
        {
            if (!status.HasObservation)
                status.Refresh();

            // Built from the flags; the failure text is logged, not shown.
            foreach (var dependency in status.Dependencies)
            {
                ImGui.PushTextWrapPos(0f);
                if (PluginLines.Ready(dependency))
                    ImGui.TextUnformatted(PluginLines.Line(dependency));
                else
                    ImGui.TextColored(Waiting, PluginLines.Line(dependency));
                ImGui.PopTextWrapPos();
                ImGui.TextDisabled(
                    $"  Installed {dependency.InstalledVersion ?? "?"}, API {dependency.ProviderApiVersion ?? "?"}");
            }

            foreach (var host in status.OptionalHosts)
                ImGui.TextUnformatted(PluginLines.Optional(host.DisplayName));
            if (ImGui.Button("Refresh plugin status"))
                status.Refresh();
        }

        private static Vector4 ColorFor(ServerConnectionState state) => state switch
        {
            ServerConnectionState.SyncReady or ServerConnectionState.Syncing => Good,
            ServerConnectionState.SignInRefused or ServerConnectionState.Unreachable or
                ServerConnectionState.NotConfigured => Bad,
            _ => Waiting,
        };
    }
}
