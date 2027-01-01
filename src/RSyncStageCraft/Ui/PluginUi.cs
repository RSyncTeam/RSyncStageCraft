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
    private readonly MainWindowCommand mainCommand;
    private readonly SceneToolsPanel sceneTools;
    private readonly WindowSystem windows = new("RSyncStageCraft");
    private readonly PluginMainWindow mainWindow;
    private readonly MainWindowNavigation navigation;
    private readonly ActorWindow actorWindow;
    private readonly FurnitureWindow furnitureWindow;
    private readonly FurnitureGizmoOverlay gizmoOverlay;
    private readonly HumanGizmoOverlay humanGizmoOverlay;
    private readonly FurnitureLoadingIndicator loadingIndicator;
    // The one selection, the floating Object controls window and the windows' rectangles.
    private readonly SelectionCoordinator selection;
    private readonly ObjectControlsWindow objectControls;
    private readonly RscWindowTracker windowTracker = new();
    // Settings, Storage's folder picker, drawn last in each frame, outside every RSC window.
    private readonly StorageFolderPicker folderPicker = StorageFolderPicker.ForThisPc();
    private bool pressClaimed;
    // How many frames each RSC window has been open (its first frames claim the viewport until it is drawn).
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
        ICommandManager commands,
        Func<ClientPlace?> location,
        Func<PlayerPose?> pose,
        Func<uint, string?> layoutZone,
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
        // Every select goes through the coordinator, which routes by kind and clears the other gizmo.
        selection = new SelectionCoordinator(new ConnectionSelectionTargets(connection, location));
        navigation = new MainWindowNavigation(selection.Select);
        navigation.Restore(connection.Configuration.LastMainTab);
        bool ProtectedPath(string path)
        {
            var storage = connection.Storage;
            var plan = storage.Startup.Plan;
            return Overlaps(storage.Layout.ConfigDirectory) || Overlaps(storage.ActiveRoot) ||
                Overlaps(storage.Startup.ActiveRoot) || Overlaps(storage.Pending.Root) ||
                Overlaps(plan?.SourceRoot) || Overlaps(plan?.DestinationRoot);

            bool Overlaps(string? root) => root != null && Core.Storage.StorageDestination.Overlaps(path, root);
        }
        folderPicker.ProtectedPath = ProtectedPath;
        sceneTools = new(connection, location, pose, selection, ProtectedPath, layoutZone);
        // Object controls draws the furniture and actor tabs' editors; the tabs and Scene here draw their lists.
        var icons = new FurnitureIcons(textures);
        furnitureWindow = new FurnitureWindow(connection, icons, location, pose, selection);
        actorWindow = new ActorWindow(connection, location, pose, selection, navigation, icons);
        mainWindow = new PluginMainWindow(
            status,
            connection,
            location,
            navigation,
            sceneTools, new SceneHereTab(connection, location, navigation, selection, pose, icons),
            new ObjectRowMenu(connection, location, pose, selection, actorWindow, furnitureWindow),
            furnitureWindow,
            actorWindow,
            new AppearanceWindow(connection, navigation, log),
            windowTracker,
            folderPicker);
        objectControls = new ObjectControlsWindow(connection, selection, actorWindow, furnitureWindow, windowTracker);
        // Written only on a selection change (a per-frame write would undo Dalamud's Esc close).
        selection.Attach(open => objectControls.IsOpen = open, objectControls.BringToFront);
        // The gizmos follow Object controls, not the main window; the input claim is fixed before they draw.
        gizmoOverlay = new FurnitureGizmoOverlay(connection, () => objectControls.GizmoShown, () => pressClaimed);
        humanGizmoOverlay = new HumanGizmoOverlay(connection, () => objectControls.GizmoShown, () => pressClaimed);
        loadingIndicator = new FurnitureLoadingIndicator(connection, location);
        dependencyChanges = new DependencyChangeRefreshGate(observations);
        windows.AddWindow(mainWindow);
        // After the main window, so a tab's "Editing in Object controls" decision is made first in each frame.
        windows.AddWindow(objectControls);

        mainCommand = new MainWindowCommand(commands.AddHandler, commands.RemoveHandler, log);
        try
        {
            uiBuilder.Draw += Draw;
            uiBuilder.OpenMainUi += OpenMain;
            uiBuilder.OpenConfigUi += OpenConfig;
            pluginInterface.ActivePluginsChanged += OnActivePluginsChanged;
        }
        catch
        {
            mainCommand.Dispose();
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

        mainCommand.Dispose();
        // Close UI admission before the observational dependency adapters are
        // disposed. No later draw can probe a registry whose lifetime ended.
        pluginInterface.ActivePluginsChanged -= OnActivePluginsChanged;
        uiBuilder.OpenConfigUi -= OpenConfig;
        uiBuilder.OpenMainUi -= OpenMain;
        uiBuilder.Draw -= Draw;
        windows.RemoveAllWindows();
        // An open folder picker is closed and its result dropped; it never opens again.
        furnitureWindow.StopCatalogue();
        folderPicker.Dispose();
        sceneTools.Close();
        // An unfinished field edit is dropped, never committed, on unload.
        furnitureWindow.DiscardEdits();
        actorWindow.DiscardEdits();
        connection.History.Clear();
    }

    private void Draw()
    {
        if (Volatile.Read(ref disposed) != 0)
            return;

        var refresh = dependencyChanges.TryConsume();
        if (mainCommand.TryConsume())
            OpenMain();
        else if (refresh)
            mainWindow.Refresh();
        // The windows' rectangles and handles from the last frame are kept for this frame's claim and placement.
        windowTracker.BeginFrame();
        // The per-frame checks run here, before any window, whether or not the main window is open.
        // 1. A scene, connection or session change clears the history; then any of this
        // client's history that another change made stale is dropped (nothing is sent for either).
        connection.History.ObserveContext(connection.Service.SessionSerial, location()?.Scene);
        connection.History.Observe(connection.Current, connection.EditInFlight);
        // 2. A selection that is no longer here (by its kind's rule) is dropped, which closes Object controls.
        selection.ObserveHere();
        // 3. Confirm delete is disarmed by any selection change, whichever editor (if any) is drawn.
        // The same per-frame observation cancels an open field edit before any commit.
        actorWindow.ObserveSelection();
        // The furniture and light Confirm delete, by the same rule.
        furnitureWindow.ObserveSelection();
        // 4. Object controls' rectangle for this frame, then the input claim the overlays apply.
        sceneTools.BeforeWindows();
        var previewing = sceneTools.Previewing;
        if (!objectControls.Suppressed && sceneTools.LayoutsOpen)
        {
            furnitureWindow.DiscardEdits();
            actorWindow.DiscardEdits();
            gizmoOverlay.CancelForLayouts();
        }
        objectControls.Suppressed = sceneTools.LayoutsOpen;
        mainWindow.ApplyPreview(previewing);
        if (!objectControls.Suppressed) objectControls.Prepare();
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
        connection.Notices.Draw(connection, mainWindow.ShowingAppearances);
        windows.Draw();
        // 7. A window Dalamud began but did not draw (collapsed) is kept as its
        // title bar for the next frame's claim. Only an open window: Dalamud's fade-out after a close begins the same
        // ImGui window for a few frames, and that stand-in is not a live RSC window.
        windowTracker.ObserveBegun(RscWindowTracker.Main,
            mainWindow.IsOpen ? ImGuiWindowState.BegunThisFrame(mainWindow.WindowName) : null);
        windowTracker.ObserveBegun(RscWindowTracker.ObjectControls,
            objectControls.IsOpen ? ImGuiWindowState.BegunThisFrame(objectControls.WindowName) : null);
        // 8. The folder picker last, at the top level (outside every ImGui scope). It reads folders only
        // before its window begins or after it ends, closes itself (dropping a result not taken) when Settings, Storage was
        // not drawn this frame, and closes every scope it opens whatever happens inside (StorageFolderPicker).
        sceneTools.EndFrame();
        folderPicker.Draw();
    }

    /// <summary>
    /// Whether this frame's left press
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
        // While the folder picker is open, every press is RSC's (the picker is not a tracked window).
        if (StorageFolderPicker.ClaimsPress(folderPicker.IsOpen || sceneTools.LayoutsOpen, pressed: true))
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
        private readonly SceneToolsPanel tools;
        private readonly ObjectRowMenu menu;
        private readonly FurnitureWindow furniture;
        private readonly ActorWindow actors;
        private readonly AppearanceWindow appearances;
        private readonly RscWindowTracker tracker;
        // Settings, Storage (local storage only; the server's is shown in Appearances).
        private readonly StorageSection storage;
        private string endpointDraft;
        private string keyDraft = string.Empty;
        private string? saveMessage;
        private SettingsSection? revealSection;
        private bool preferencesUnsaved;
        private bool Expanded(SettingsSection section) =>
            (connection.Configuration.ExpandedSettings & (1 << (int)section)) != 0;
        private bool editConnection;
        private bool forgetKey;

        internal PluginMainWindow(
            PluginStatusModel status,
            PluginConnection connection,
            Func<ClientPlace?> location,
            MainWindowNavigation navigation,
            SceneToolsPanel tools, SceneHereTab sceneHere,
            ObjectRowMenu menu,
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
            this.tools = tools;
            this.menu = menu;
            this.furniture = furniture;
            this.actors = actors;
            this.appearances = appearances;
            this.tracker = tracker;
            storage = new StorageSection(folderPicker);
            endpointDraft = ServerConnectionSettings.DisplayAddress(connection.Configuration.ServerEndpoint);
            SizeConstraints = new WindowSizeConstraints
            {
                MinimumSize = new Vector2(560, 600),
                MaximumSize = new Vector2(1400, 1800),
            };
        }

        // Notifications draw first. Suppress only the generic upload reminder while its details are visible.
        private int lastAppearancesFrame = -2;
        internal bool ShowingAppearances => IsOpen && lastAppearancesFrame == ImGui.GetFrameCount() - 1;

        internal void Refresh() => status.Refresh();

        private readonly PreviewCollapse previewCollapse = new();

        internal void ApplyPreview(bool active)
        {
            CollapsedCondition = ImGuiCond.Always;
            Collapsed = previewCollapse.Update(active, IsOpen, ImGui.GetFrameCount());
            if (Collapsed == true) Flags |= ImGuiWindowFlags.NoSavedSettings;
            else Flags &= ~ImGuiWindowFlags.NoSavedSettings;
        }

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
            menu.Clear();
            editConnection = false;
            forgetKey = false;
            keyDraft = string.Empty;
            appearances.MainWindowClosed();
            base.OnClose();
        }

        public override void Draw()
        {
            // This window's rectangle and handle, for the next frame's input claim.
            previewCollapse.Expanded(ImGui.GetFrameCount());
            tracker.Record(RscWindowTracker.Main, ImGuiWindowState.CurrentWindow(), ImGui.GetWindowPos(), ImGui.GetWindowSize());
            appearances.ProcessCompletions();
            var current = connection.Service.Status;
            var here = location();
            DrawStatusStrip(current, here);
            if(connection.HumanAppearanceDebug is { Sharing:true } active && active.ActorNotice is { } notice)
            {
                ImGui.TextWrapped(notice);
                if (active.Savings is { } estimate) HumanLookControls.Info(estimate);
                if (active.CanCancelShare)
                {
                    if (ImGui.SmallButton("Cancel transfer")) active.CancelShare();
                    HumanLookControls.ItemTooltip("Stop before submitting this change. Remaining queued changes will also stop.");
                }
                var queued=active.WaitingLabels;
                if(queued.Length>0 && ImGui.TreeNode($"Queued ({queued.Length}/5)###queued-shares"))
                {
                    for(int i=0;i<queued.Length;i++)
                    {
                        if(ImGui.SmallButton($"Remove##queue{i}")) { active.CancelWaiting(i); break; }
                        HumanLookControls.ItemTooltip("Remove only this waiting change. The active transfer continues.");
                        ImGui.SameLine();
                        ImGui.PushTextWrapPos(0f);
                        ImGui.TextUnformatted(queued[i]);
                        ImGui.PopTextWrapPos();
                    }
                    ImGui.TreePop();
                }
            }
            DrawBanner(current, here?.Scene is not null);
            if (connection.Storage.RequiresAttention &&
                (navigation.Current != MainTab.Settings || !Expanded(SettingsSection.Storage)))
            {
                ImGui.TextColored(Waiting, "Storage needs attention.");
                PanelWidgets.NextButton("Open Storage");
                if (ImGui.SmallButton("Open Storage"))
                {
                    revealSection = SettingsSection.Storage;
                    navigation.Request(MainTab.Settings);
                }
            }
            ImGui.Spacing();

            using var bar = ImRaii.TabBar("##rsc-main-tabs");
            if (!bar.Success)
                return;
            foreach (var (label, tab) in PluginNavigation.Tabs)
            {
                var flags = navigation.Requested == tab ? ImGuiTabItemFlags.SetSelected : ImGuiTabItemFlags.None;
                using var item = ImRaii.TabItem(label, flags);
                if (!item.Success)
                    continue;
                if (navigation.Requested is null && connection.Configuration.LastMainTab!=tab.ToString())
                    connection.SaveScenePreferences(tab.ToString());
                if (navigation.ObserveActive(tab))
                {
                    if (tab == MainTab.Appearances)
                        appearances.Entered();
                    else
                        appearances.Disarm();
                    forgetKey = false;
                }
                using var content = ImRaii.Child("##rsc-tab-content", new Vector2(-1, -1), false, ImGuiWindowFlags.None);
                if (content.Success)
                {
                    menu.Begin(tab);
                    DrawTab(tab);
                    menu.Draw();
                }
            }
        }

        private void DrawTab(MainTab tab)
        {
            switch (tab)
            {
                case MainTab.SceneHere:
                    sceneHere.Draw(menu, tools);
                    break;
                case MainTab.FurnitureAndLights:
                    furniture.Draw(menu);
                    break;
                case MainTab.Actors:
                    actors.Draw(menu);
                    break;
                case MainTab.Appearances:
                    lastAppearancesFrame = ImGui.GetFrameCount();
                    appearances.Draw();
                    break;
                case MainTab.Settings:
                    DrawSettings();
                    break;
            }
        }

        private void DrawStatusStrip(ServerConnectionStatus current, ClientPlace? here)
        {
            using (ImRaii.PushFont(UiBuilder.IconFont))
                ImGui.TextColored(ColorFor(current.State), FontAwesomeIcon.Circle.ToIconString());
            ImGui.SameLine();
            var parts = new List<string>(4) { StatusStrip.StateName(current.State) };
            if (StatusStrip.SyncName(current.State) is { } sync)
                parts.Add(sync);
            if (here is not null)
                parts.Add(PlaceLabels.Short(here.Location.DescribeLines(here.Names)));
            ImGui.TextWrapped(string.Join(" · ", parts));
            if (here is not null && ImGui.IsItemHovered())
                ImGui.SetTooltip(PlaceLabels.Full(here.Location.DescribeLines(here.Names)));
            if (StatusStrip.SecondLine(current, DateTimeOffset.UtcNow) is { } second)
                ImGui.TextDisabled(second);
        }

        private void DrawBanner(ServerConnectionStatus current, bool locationKnown)
        {
            var summary = MainBanner.For(current, locationKnown);
            if (connection.KeyNeedsReview && summary is null)
                summary = new("Review the saved access key.", BannerAction.OpenSettings);
            if (summary is not { } banner)
                return;
            ImGui.Spacing();
            ImGui.TextColored(banner.Action == BannerAction.None ? Waiting : Bad, banner.Text);
            if (banner.Action == BannerAction.None ||
                (navigation.Current == MainTab.Settings && Expanded(SettingsSection.Connection)))
                return;
            if (banner.Action != BannerAction.OpenSettings &&
                PluginNavigation.NeedsConnectionEditor(current.State, connection.KeyNeedsReview))
            {
                PanelWidgets.NextButton("Edit connection");
                if (ImGui.Button("Edit connection##banner"))
                {
                    revealSection = SettingsSection.Connection;
                    editConnection = true;
                    navigation.Request(MainTab.Settings);
                }
            }
            PanelWidgets.NextButton(MainBanner.Label(banner.Action));
            if (!ImGui.Button($"{MainBanner.Label(banner.Action)}##rsc-banner"))
                return;
            switch (banner.Action)
            {
                case BannerAction.OpenSettings:
                    revealSection = SettingsSection.Connection;
                    editConnection = true;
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

        internal const string CopyDiagnosticIdLabel = "Copy diagnostic id##about-run-id";
        internal const string CopyDiagnosticIdNote =
            "Copies this load's diagnostic id, for a problem report. It names this plugin load only, not you or your PC.";

        private string? warningDraft;
        private void DrawSettings()
        {
            foreach (var (label, section) in PluginNavigation.SettingsSections)
            {
                var reveal = revealSection == section;
                var expanded = Expanded(section);
                ImGui.SetNextItemOpen(reveal || expanded, ImGuiCond.Always);
                var open = ImGui.CollapsingHeader(label);
                if (reveal)
                {
                    ImGui.SetScrollHereY(0f);
                    revealSection = null;
                }
                if (open != expanded)
                {
                    connection.Configuration.ExpandedSettings ^= 1 << (int)section;
                    preferencesUnsaved = !connection.SaveBuildingPreferences();
                }
                if (open)
                {
                    using var id=ImRaii.PushId((int)section);
                    DrawSection(section);
                    ImGui.Spacing();
                }
                else if (section == SettingsSection.Connection) forgetKey=false;
            }
            if (preferencesUnsaved) ImGui.TextWrapped("Section preferences could not be saved.");
        }

        private void DrawSection(SettingsSection section)
        {
            switch (section)
            {
                case SettingsSection.Connection:
                    DrawServer();
                    break;
                case SettingsSection.General:
                    var confirmLook=connection.Configuration.ConfirmLookReplacement;
                    if(ImGui.Checkbox("Confirm appearance changes",ref confirmLook))
                        connection.SetConfirmLookReplacement(confirmLook);
                    var confirmProps=connection.Configuration.ConfirmPropDeletion;
                    if(ImGui.Checkbox("Confirm furnishing and light deletion",ref confirmProps))
                        connection.SetConfirmPropDeletion(confirmProps);
                    break;
                case SettingsSection.Storage:
                    appearances.DrawUsageOnly();
                    storage.Draw(connection);
                    break;
                case SettingsSection.Transfers:
                    {
                        var shareBc7=connection.Configuration.ShareBc7;
                        if(ImGui.Checkbox("Convert eligible textures to BC7 when sharing",ref shareBc7))
                            connection.SetShareBc7(shareBc7);
                        HumanLookControls.Info("Lossy compression can reduce uploads and may change texture quality. Saved originals stay unchanged.");
                        warningDraft??=connection.Configuration.TransferWarningMb.ToString();
                        ImGui.SetNextItemWidth(UiText.Scaled(80));
                        ImGui.InputText("Warn above (MB)",ref warningDraft,16);
                        HumanLookControls.Info("The estimate excludes files already available to your account. Actual network usage may differ.");
                        if(AppearanceForm.TryWarning(warningDraft,out var limit))
                        {
                            if(limit!=connection.Configuration.TransferWarningMb && ImGui.Button("Apply warning limit"))
                                connection.SetTransferWarning(limit);
                        }
                        else ImGui.TextWrapped("Enter 1 to 10,000 MB.");
                        if(warningDraft!=connection.Configuration.TransferWarningMb.ToString() && ImGui.SmallButton("Revert limit"))
                            warningDraft=connection.Configuration.TransferWarningMb.ToString();
                        ImGui.TextWrapped("Warnings only count new uploads and won’t pause sharing.");
                    }
                    break;
                case SettingsSection.Plugins:
                    DrawDependencies();
                    break;
                case SettingsSection.Diagnostics:
                    if (status.RunId is { } runId)
                    {
                        if (ImGui.Button(CopyDiagnosticIdLabel))
                            ImGui.SetClipboardText(runId.ToString("N"));
                        HumanLookControls.ItemTooltip(CopyDiagnosticIdNote);
                    }
                    ImGui.Spacing();
                    DrawLocation();
                    ImGui.Separator();
                    foreach (var line in AboutLines.For(typeof(PluginUi).Assembly.GetName().Version))
                        ImGui.TextWrapped(line);
                    break;
            }
        }

        private void DrawServer()
        {
            var current = connection.Service.Status;
            ImGui.TextUnformatted($"Server · {StatusStrip.StateName(current.State)}");
            if (StatusStrip.Host(connection.Configuration.ServerEndpoint) is { } host)
                ImGui.TextWrapped(host);
            if (current.IsConnected)
                ImGui.TextDisabled($"Objects held from the server: {current.HeldObjects}");

            if (connection.Configuration.ConnectEnabled)
            {
                if (ImGui.Button("Disconnect"))
                    connection.SetEnabled(false);
                PanelWidgets.NextButton("Reconnect");
                if (ImGui.Button("Reconnect"))
                    connection.Reconnect();
            }
            else if (ImGui.Button("Connect##settings"))
                connection.SetEnabled(true);

            var required = PluginNavigation.NeedsConnectionEditor(current.State, connection.KeyNeedsReview);
            if (!required)
            {
                PanelWidgets.NextButton("Edit connection");
                if (ImGui.Button(editConnection ? "Close editor" : "Edit connection"))
                {
                    editConnection = !editConnection;
                    forgetKey = false;
                    keyDraft = string.Empty;
                }
            }
            if (saveMessage is not null)
                ImGui.TextWrapped(saveMessage);
            if (!required && !editConnection)
                return;
            ImGui.Spacing();
            var width = Math.Max(1, ImGui.GetContentRegionAvail().X - UiText.Scaled(120));
            ImGui.SetNextItemWidth(width);
            ImGui.InputText("Address", ref endpointDraft, 256);
            ImGui.SetNextItemWidth(width);
            ImGui.InputText("Access key", ref keyDraft, 256, ImGuiInputTextFlags.Password);
            if (!connection.HasStoredKey && connection.KeyNeedsReview)
                ImGui.TextWrapped("The saved key could not be matched to this server. Enter its key again or forget the saved key.");
            else
                HumanLookControls.Info(connection.HasStoredKey
                    ? "Leave the key blank to keep it for this server only."
                    : "Paste the access key you were given.");
            if (ImGui.Button("Save connection"))
            {
                var error = connection.SaveSettings(endpointDraft, keyDraft);
                saveMessage = error ?? "Saved.";
                editConnection = error is not null;
                forgetKey = false;
                keyDraft = string.Empty;
            }
            if (!connection.HasStoredKey && !connection.KeyNeedsReview)
                return;
            ImGui.Separator();
            if (!forgetKey)
            {
                if (ImGui.SmallButton("Forget saved key…"))
                    forgetKey = true;
                return;
            }
            ImGui.TextWrapped("Remove the saved key from this PC? You will need it again to connect.");
            if (ImGui.Button("Confirm removal##key"))
            {
                forgetKey = false;
                keyDraft = string.Empty;
                saveMessage = connection.ForgetKey()
                    ? "Key removed."
                    : $"The key is forgotten for now, but its saved file could not be deleted and " +
                      $"will load again next time. Close the game and delete {ProtectedAccessKeyStore.FileName} in the plugin's config folder.";
            }
            ImGui.SameLine();
            if (ImGui.Button("Cancel##key"))
                forgetKey = false;
        }

        private void DrawLocation()
        {
            ImGui.TextUnformatted("Location");
            HumanLookControls.Info("Read from your game client only.");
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
            var technical = ImGui.CollapsingHeader("Versions and API details");
            foreach (var dependency in status.Dependencies.OrderBy(PluginLines.Ready))
            {
                ImGui.PushTextWrapPos(0f);
                if (PluginLines.Ready(dependency))
                    ImGui.TextUnformatted(PluginLines.Line(dependency));
                else
                    ImGui.TextColored(Waiting, PluginLines.Line(dependency));
                ImGui.PopTextWrapPos();
                if (technical)
                    ImGui.TextDisabled($"  Installed {dependency.InstalledVersion ?? "?"}, API {dependency.ProviderApiVersion ?? "?"}");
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
