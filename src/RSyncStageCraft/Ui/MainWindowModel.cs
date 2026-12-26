using RSyncStageCraft.Core.Connection;
using RSyncStageCraft.Core.Dependencies;
using RSyncStageCraft.Core.Furniture;
using RSyncStageCraft.Core.Protocol;
using RSyncStageCraft.Core.Receiver;
using RSyncStageCraft.Core.Actors.Humans;

namespace RSyncStageCraft.Ui;

/// <summary>The main window's tabs, in the order they are drawn.</summary>
internal enum MainTab
{
    SceneHere,
    FurnitureAndLights,
    Actors,
    Appearances,
    Settings,
}

/// <summary>
/// Remember the last tab for this session. Settings opens its own tab. A normal tab change clears selection,
/// which ends any drag and closes Object controls.
/// <para>Opening a target in its tab replaces the selection directly so the gizmos never see an intermediate
/// clear. Closing the main window drops pending navigation but preserves selection.
/// <see cref="GizmoVisibility"/> follows Object controls.</para>
/// </summary>
internal sealed class MainWindowNavigation
{
    private readonly Action<RscObjectId?> select;
    private MainTab? requestedTab;
    private RscObjectId? requestedObject;

    /// <param name="select">The selection coordinator's <c>Select</c> (<see cref="SelectionCoordinator"/>).</param>
    internal MainWindowNavigation(Action<RscObjectId?> select)
    {
        ArgumentNullException.ThrowIfNull(select);
        this.select = select;
    }

    /// <summary>The tab shown now (Scene here until another is shown).</summary>
    internal MainTab Current { get; private set; } = MainTab.SceneHere;

    internal void Restore(string? name)
    {
        if(Enum.TryParse<MainTab>(name,out var tab) && Enum.IsDefined(tab) && tab.ToString()==name)
            Request(tab);
    }

    /// <summary>A tab the window must switch to on its next frame, if any.</summary>
    internal MainTab? Requested => requestedTab;
    internal bool HumanPlacement { get; set; } = true;
    internal bool OpenSharedLooks { get; set; }

    internal void OpenSettings() => Request(MainTab.Settings);

    /// <summary>Switches to a tab on the next frame. A pending object selection is dropped.</summary>
    internal void Request(MainTab tab)
    {
        requestedTab = tab;
        requestedObject = null;
    }

    /// <summary>"Open in its tab" (Scene here): switch to the object's tab, then select it.</summary>
    internal void RequestSelect(MainTab tab, RscObjectId objectId)
    {
        requestedTab = tab;
        requestedObject = objectId;
    }

    /// <summary>
    /// Reports the tab the tab bar drew as active this frame. A change clears
    /// the selection, unless a select request with an object is pending for
    /// the tab entered: then the requested object is selected directly,
    /// without the clear before it. A pending request for that tab is
    /// applied. Returns true when the shown tab changed.
    /// </summary>
    internal bool ObserveActive(MainTab active)
    {
        var changed = active != Current;
        var requested = requestedTab == active ? requestedObject : null;
        if (changed)
        {
            Current = active;
            if (requested is null)
                select(null);
        }
        if (requestedTab == active)
        {
            requestedTab = null;
            requestedObject = null;
            if (requested is { } chosen)
                select(chosen);
        }
        return changed;
    }

    /// <summary>
    /// Closing the main window drops a pending "Open in its tab" request and
    /// keeps the selection: Object controls, its editor and the gizmo
    /// stay on the selected object.
    /// </summary>
    internal void Closed()
    {
        requestedTab = null;
        requestedObject = null;
        OpenSharedLooks = false;
    }
}

/// <summary>
/// The selected object's gizmo is shown while Object
/// controls is open on it, whatever the main window's state and tab. The
/// overlays keep their own checks (Show gizmo, editable, a human visible, the
/// camera, saving).
/// </summary>
internal static class GizmoVisibility
{
    internal static bool Shown(bool objectControlsOpen) => objectControlsOpen;
}

internal enum BannerAction
{
    None,
    OpenSettings,
    Connect,
    Reconnect,
}

/// <summary>The single banner under the status strip, when something needs doing.</summary>
internal sealed record MainBanner(string Text, BannerAction Action)
{
    internal const string UnknownLocation =
        "Your location is not known yet, so nothing here is placed or drawn. " +
        "Wait a moment after arriving; if it stays, change area and come back.";

    /// <summary>
    /// At most one banner, by priority: needs settings, sign-in refused, not
    /// connected (off, unreachable or stopped), unknown location. No banner
    /// is shown for a missing plugin: no plugin is needed to connect, place or
    /// draw. The texts are the connection's existing details.
    /// </summary>
    internal static MainBanner? For(ServerConnectionStatus status, bool locationKnown)
    {
        ArgumentNullException.ThrowIfNull(status);
        return status.State switch
        {
            ServerConnectionState.NotConfigured => new(status.Detail, BannerAction.OpenSettings),
            ServerConnectionState.SignInRefused => new(status.Detail, BannerAction.Reconnect),
            ServerConnectionState.Disabled => new(status.Detail, BannerAction.Connect),
            ServerConnectionState.Unreachable or ServerConnectionState.Stopped =>
                new(status.Detail, BannerAction.Reconnect),
            _ when !locationKnown => new(UnknownLocation, BannerAction.None),
            _ => null,
        };
    }

    internal static string Label(BannerAction action) => action switch
    {
        BannerAction.OpenSettings => "Settings",
        BannerAction.Connect => "Connect",
        BannerAction.Reconnect => "Reconnect",
        _ => string.Empty,
    };
}

/// <summary>The status strip above the tabs. Built from local data only.</summary>
internal static class StatusStrip
{
    /// <summary>The state name. Never the enum name of an unknown value.</summary>
    internal static string StateName(ServerConnectionState state) => state switch
    {
        ServerConnectionState.Disabled => "Off",
        ServerConnectionState.NotConfigured => "Needs settings",
        ServerConnectionState.WaitingForDependencies => "Waiting",
        ServerConnectionState.Connecting => "Connecting",
        ServerConnectionState.Syncing or ServerConnectionState.SyncReady => "Connected",
        ServerConnectionState.SignInRefused => "Sign-in refused",
        ServerConnectionState.Unreachable => "Server unreachable",
        ServerConnectionState.Stopped => "Stopped",
        _ => "Not connected",
    };

    /// <summary>"Up to date" or "Catching up" while connected; otherwise none.</summary>
    internal static string? SyncName(ServerConnectionState state) => state switch
    {
        ServerConnectionState.SyncReady => "Up to date",
        ServerConnectionState.Syncing => "Catching up",
        _ => null,
    };

    /// <summary>
    /// The server's host name only: no scheme, port, path, query or user
    /// information. None when the address is empty or not a URL (the strip
    /// then leaves it out; Settings shows the address as typed).
    /// </summary>
    internal static string? Host(string? endpoint) =>
        Uri.TryCreate(endpoint?.Trim(), UriKind.Absolute, out var uri) && !string.IsNullOrEmpty(uri.Host)
            ? uri.IdnHost
            : null;

    /// <summary>
    /// The second line, only when there is something to say: the retry
    /// countdown, or the detail of a state no banner covers (connecting or
    /// waiting). A sign-in refusal is in the banner directly below.
    /// </summary>
    internal static string? SecondLine(ServerConnectionStatus status, DateTimeOffset now)
    {
        ArgumentNullException.ThrowIfNull(status);
        if (status.RetryAt is { } retryAt && retryAt - now > TimeSpan.Zero)
            return $"Retrying in {Math.Ceiling((retryAt - now).TotalSeconds):0} s.";
        return status.State is ServerConnectionState.Connecting or ServerConnectionState.WaitingForDependencies &&
               !string.IsNullOrWhiteSpace(status.Detail)
            ? status.Detail
            : null;
    }
}

/// <summary>Place names from the existing location description (<c>ClientLocation.DescribeLines</c>).</summary>
internal static class PlaceLabels
{
    private const string WorldPrefix = "World: ";
    private const string IdsPrefix = "IDs: ";

    /// <summary>The short name for the status strip: the place without the world and the raw IDs.</summary>
    internal static string Short(IReadOnlyList<string> lines) =>
        string.Join(", ", lines.Where(line =>
            !line.StartsWith(WorldPrefix, StringComparison.Ordinal) &&
            !line.StartsWith(IdsPrefix, StringComparison.Ordinal)));

    /// <summary>The full description for the Scene here heading: everything but the raw IDs.</summary>
    internal static string Full(IReadOnlyList<string> lines) =>
        string.Join(", ", lines.Where(line => !line.StartsWith(IdsPrefix, StringComparison.Ordinal)));
}

/// <summary>
/// The Scene here ownership column. Only data the client already
/// has: actors carry an owner ID with an optional display name; furniture
/// and lights carry only a creator ID and any member may edit them, so no
/// name is ever shown for them.
/// </summary>
internal static class SceneOwnership
{
    internal static string ForActor(ActorState actor, RscUserId? self, Func<RscUserId, string?> nameOf)
    {
        ArgumentNullException.ThrowIfNull(actor);
        if (ActorOwnership.IsEditableBy(actor, self))
            return "Yours";
        var label = ActorOwnership.OwnerLabel(actor, nameOf);
        return $"{label} (only {label} can change it)";
    }

    /// <summary>Identify shared humans by owner ID without a name annotation.</summary>
    internal static string ForHuman(HumanActorState human, RscUserId? self)
    {
        ArgumentNullException.ThrowIfNull(human);
        if (HumanActorsHere.IsEditableBy(human, self))
            return "Yours";
        var label = HumanActorsHere.OwnerLabel(human);
        return $"{label} (only {label} can change it)";
    }

    internal static string ForShared(RscUserId creator, RscUserId? self) =>
        self is not { } me || !me.IsValid
            ? "Shared"
            : creator == me
                ? "Shared · placed by you"
                : "Shared · placed by another player";
}

internal sealed record SceneHereRow(RscObjectId ObjectId, string Name, string Kind, string Ownership, MainTab Tab,
    RscUserId PlacedBy = default, AuthoritativeObjectState? State = null)
{
    internal string DisplayKind => Kind == SceneHere.ActorKind ? "Creature" : Kind == SceneHere.HumanKind ? "Human" : Kind;
}

internal enum PlacedBy { Everyone, Me, Others }

internal sealed class SceneFilter
{
    internal PlacedBy Choice { get; set; }

    internal bool Accepts(SceneHereRow row, RscUserId? self) =>
        Choice == PlacedBy.Everyone || self is not { IsValid: true } || !row.PlacedBy.IsValid ||
        (row.PlacedBy == self) == (Choice == PlacedBy.Me);

    internal static bool Matches(SceneHereRow row, SceneSearch search) =>
        search.Matches(row.Name, row.DisplayKind) || search.Matches(row.Kind) ||
        row.State?.CustomName is { } custom && search.Matches(custom);

    internal void Reveal(SceneHereRow row, RscUserId? self, SceneSearch search)
    {
        if (!Accepts(row, self))
            Choice = PlacedBy.Everyone;
        if (!Matches(row, search))
            search.Clear();
    }
}

/// <summary>The Scene here overview, from the shared state at this place.</summary>
internal static class SceneHere
{
    /// <summary>The corrected "Retry all scene objects" tooltip: it redraws actors too.</summary>
    internal const string RetryTooltip =
        "Releases and redraws every furniture item, light and actor at this place, not only the failed ones.\n" +
        "The whole scene may briefly disappear and redraw.";

    internal const string FurnitureKind = "Furniture";
    internal const string LightKind = "Light";
    internal const string ActorKind = "Actor";
    internal const string HumanKind = "Human actor";

    /// <summary>The scene's shared humans (already the current scene's, in object order), after the other rows.</summary>
    internal static string HumanLabel(HumanActorState human) => $"Human #{human.ObjectId.Value.ToString("N")[..6]}";

    internal static IReadOnlyList<SceneHereRow> HumanRows(
        IReadOnlyList<HumanActorState> humans,
        RscUserId? self,
        Func<string, string>? lookName=null) =>
        humans
            .OrderBy(human => human.ObjectId.Value)
            .Select(human => new SceneHereRow(human.ObjectId, lookName?.Invoke(human.AppearanceBundleId) ?? HumanLabel(human), HumanKind,
                SceneOwnership.ForHuman(human, self), MainTab.Actors, human.OwnerId, human))
            .ToArray();

    /// <summary>Furniture, then lights, then actors, each in object order.</summary>
    internal static IReadOnlyList<SceneHereRow> Rows(
        IEnumerable<AuthoritativeObjectState> objects,
        SceneLocation place,
        RscUserId? self,
        Func<FurnitureState, string> furnitureName,
        Func<ActorState, string> actorName,
        Func<RscUserId, string?> ownerName) =>
        objects
            .Where(state => state.Location == place && state is FurnitureState or LightState or ActorState)
            .OrderBy(state => state switch { FurnitureState => 0, LightState => 1, _ => 2 })
            .ThenBy(state => state.ObjectId.Value)
            .Select(state => state switch
            {
                FurnitureState furniture => new SceneHereRow(furniture.ObjectId, furnitureName(furniture), FurnitureKind,
                    SceneOwnership.ForShared(furniture.CreatorId, self), MainTab.FurnitureAndLights, furniture.CreatorId, furniture),
                LightState light => new SceneHereRow(light.ObjectId, "Point light", LightKind,
                    SceneOwnership.ForShared(light.CreatorId, self), MainTab.FurnitureAndLights, light.CreatorId, light),
                ActorState actor => new SceneHereRow(actor.ObjectId, actorName(actor), ActorKind,
                    SceneOwnership.ForActor(actor, self, ownerName), MainTab.Actors, actor.OwnerId, actor),
                _ => throw new InvalidOperationException(),
            })
            .ToArray();

    /// <summary>"Furniture n · Lights n · Actors n of max".</summary>
    internal static string Counts(IReadOnlyList<SceneHereRow> rows, int maximumActors) =>
        $"Furniture {rows.Count(row => row.Kind == FurnitureKind)} · " +
        $"Lights {rows.Count(row => row.Kind == LightKind)} · " +
        $"Actors {rows.Count(row => IsActor(row.Kind))} of {maximumActors}";

    // Humans count towards the actor maximum.
    private static bool IsActor(string kind) => kind is ActorKind or HumanKind;

    /// <summary>
    /// Scene here's two lists from its rows, by
    /// <see cref="SceneHereRow.Tab"/>: Actors (humans first, then
    /// non-humans, each in the rows' order) and Furnishings &amp; lights.
    /// </summary>
    internal static (IReadOnlyList<SceneHereRow> Actors, IReadOnlyList<SceneHereRow> Furnishings) Split(IReadOnlyList<SceneHereRow> rows) =>
        (rows.Where(row => row.Tab == MainTab.Actors).OrderBy(row => row.Kind == HumanKind ? 0 : 1).ToArray(),
            rows.Where(row => row.Tab != MainTab.Actors).ToArray());

    /// <summary>The count above Scene here's Actors list, "Actors n of max" (humans included).</summary>
    internal static string ActorCounts(IReadOnlyList<SceneHereRow> rows, int maximumActors) =>
        $"Actors {rows.Count(row => IsActor(row.Kind))} of {maximumActors}";

    /// <summary>The count above Scene here's Furnishings &amp; lights list, "Furniture n · Lights n".</summary>
    internal static string FurnishingCounts(IReadOnlyList<SceneHereRow> rows) =>
        $"Furniture {rows.Count(row => row.Kind == FurnitureKind)} · Lights {rows.Count(row => row.Kind == LightKind)}";

    /// <summary>
    /// A row's Kind column, with a human's compact
    /// stage text appended while it is not visible ("Human actor · queued (place) 1/2").
    /// </summary>
    internal static string KindText(SceneHereRow row, string? stage) =>
        row.Kind == HumanKind && stage is not null ? $"{row.Kind} · {stage}" : row.Kind;

    /// <summary>Retry is offered when any furniture, light or actor report has failed.</summary>
    internal static bool OffersRetry(IReadOnlyList<FurnitureUnsupportedReport> reports) =>
        reports.Any(report => report.Kind == LocalObjectReportKind.Failed);

    /// <summary>
    /// A not-drawn report's name. An actor report (identity "bnpc:&lt;row&gt;")
    /// is named by its creature, as the Actors window did; any other report
    /// by its name, as the Furniture window did.
    /// </summary>
    internal static string ReportName(FurnitureUnsupportedReport report, Func<uint, string?> creatureName)
    {
        ArgumentNullException.ThrowIfNull(report);
        if (!report.Identity.StartsWith("bnpc:", StringComparison.Ordinal))
            return report.Name ?? report.Identity;
        return uint.TryParse(report.Identity.AsSpan(5), out var baseId) && creatureName(baseId) is { } name
            ? name
            : report.Identity;
    }

    /// <summary>The one line a Furniture &amp; lights or Actors tab keeps; none when nothing is listed.</summary>
    internal static string? NotDrawnLink(int count) =>
        count > 0 ? $"{count} not drawn here — see Scene here" : null;
}

/// <summary>
/// Why a Place button is disabled, shown as its tooltip.
/// None when placing is possible. The first reason that applies wins.
/// </summary>
internal static class PlaceBlock
{
    internal const string ConnectFirst = "Connect first.";
    internal const string LocationUnknown = "Your location is not known here.";
    internal const string WaitForMove = "Wait until the current move is saved.";

    /// <param name="unsupported">Why the selected item cannot be shared, or null when it can.</param>
    internal static string? Reason(bool connected, bool locationKnown, string? unsupported, bool canEdit)
    {
        if (!connected)
            return ConnectFirst;
        if (!locationKnown)
            return LocationUnknown;
        if (unsupported is not null)
            return $"This item cannot be shared: {unsupported.TrimEnd('.')}.";
        return canEdit ? null : WaitForMove;
    }
}

/// <summary>
/// Actors tab notices, built from the flags.
/// <c>ActorSuppression.Describe()</c> is unchanged and goes to the log.
/// </summary>
internal static class ActorNotices
{
    internal const string HiddenText = "Actors are hidden on this client during GPose and cutscenes.";

    internal const string HiddenUncheckedText =
        "Actors are hidden on this client because RSC could not check for GPose or cutscenes; they reappear when it can.";

    internal static string? Hidden(Core.Actors.ActorSuppression suppression) => !suppression.Suppressed
        ? null
        : suppression.ReadFailure is not null
            ? HiddenUncheckedText
            : HiddenText;

    internal static string? LeftUntouched(int count) => count > 0
        ? $"{count} object(s) were left untouched for safety; they disappear when you change area."
        : null;
}

/// <summary>
/// The plugin lines, built from the health flags: what
/// is missing, what that disables, and the one action. A probe failure is
/// recognised by the existing <c>FailureReason</c> prefix; the failure text
/// itself goes to the log, never to the player.
/// </summary>
internal static class PluginLines
{
    internal const string Penumbra = "Penumbra";
    internal const string Glamourer = "Glamourer";
    internal const string ProbeFailurePrefix = "Dependency health probe failed: ";

    internal static bool Ready(DependencyHealth health) => health.Available && health.Compatible;

    internal static string Line(DependencyHealth health)
    {
        var name = health.Name;
        if (Ready(health))
            return $"{name}: ready";
        if (health.FailureReason?.StartsWith(ProbeFailurePrefix, StringComparison.Ordinal) == true)
            return $"{name}'s status could not be read. Press Refresh plugin status.{Effects(name)}";
        if (health.Available)
            return $"{name} is a version RSC cannot use. Update {name}, then press Refresh plugin status.{Effects(name)}";
        return name switch
        {
            Penumbra => "Penumbra is not available. Capturing your current character is disabled. " +
                        "Install or enable Penumbra, then press Refresh plugin status.",
            Glamourer => "Glamourer is not available. Capturing appearances is disabled. " +
                         "Install or enable Glamourer, then press Refresh plugin status.",
            _ => $"{name} is not available. Install or enable {name}, then press Refresh plugin status.",
        };
    }

    /// <summary>The optional-plugin line (Customize+).</summary>
    internal static string Optional(string displayName) => $"{displayName}: optional; not used by RSC.";

    /// <summary>What a missing plugin disables (no plugin is needed to connect, place or draw).</summary>
    private static string Effects(string name) => name switch
    {
        Penumbra => " Capturing your current character is disabled.",
        Glamourer => " Capturing appearances is disabled.",
        _ => string.Empty,
    };
}

/// <summary>
/// The catch-all text for a failed appearance operation.
/// It does not promise that nothing changed: an upload or rename may have
/// taken effect.
/// </summary>
internal static class AppearanceOperationText
{
    internal const string FailedText =
        "Something went wrong (details in the log). Refresh the list to see the current state, then try again.";
}

internal static class AboutLines
{
    internal static IReadOnlyList<string> For(Version? pluginVersion) =>
    [
        $"Plugin version {pluginVersion?.ToString() ?? "unknown"}",
        $"Protocol version {ProtocolConstants.CurrentVersion}",
        // ProtocolConstants.MaximumGroupMembers is 2; a test keeps the two together.
        "Supports two players",
    ];
}
