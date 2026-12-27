using System.Numerics;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface.Utility.Raii;
using RSyncStageCraft.Adapters;
using RSyncStageCraft.Core.Furniture;
using RSyncStageCraft.Core.Protocol;
using RSyncStageCraft.Core.Lights;

namespace RSyncStageCraft.Ui;

/// <summary>
/// Show local scene objects and their owners together with any rendering failures. For humans still loading,
/// use the host stage as the status. All lists select through <see cref="SelectionCoordinator"/> so Object
/// controls and the active gizmo agree.
/// </summary>
internal sealed class SceneHereTab
{
    private static float Row => UiText.Scaled(22f);
    private readonly SceneFilter filter = new();
    private readonly SceneFurnishingCache furnishings = new();
    private readonly Func<PlayerPose?> pose;
    private static readonly Vector4 Waiting = new(0.95f, 0.8f, 0.35f, 1f);
    private static readonly Vector4 Bad = new(0.95f, 0.45f, 0.4f, 1f);

    private readonly PluginConnection connection;
    private readonly Func<ClientPlace?> location;
    private readonly MainWindowNavigation navigation;
    private readonly SelectionCoordinator selection;
    private readonly FurnitureIcons icons;
    private readonly SceneSearch actorSearch = new();
    private readonly SceneSearch furnishingSearch = new();
    private readonly DistanceOrder<SceneHereRow> actorOrder = new(r => r.State);
    private readonly DistanceOrder<SceneHereRow> furnishingOrder = new(r => r.State);
    private readonly ListFollow actorsFollow = new();
    private readonly ListFollow furnishingsFollow = new();

    internal SceneHereTab(PluginConnection connection, Func<ClientPlace?> location, MainWindowNavigation navigation,
        SelectionCoordinator selection, Func<PlayerPose?> pose, FurnitureIcons icons)
    {
        this.icons = icons;
        this.pose = pose;
        this.connection = connection;
        this.location = location;
        this.navigation = navigation;
        this.selection = selection;
    }

    internal const string FurnishingsTitle = "Furnishings & lights";

    internal void Draw(ObjectRowMenu menu, SceneToolsPanel tools)
    {
        var here = location();
        if (here?.Scene is not { } place)
        {
            ImGui.TextDisabled("Unknown location.");
        }
        else
        {
            tools.Draw(place);
            var snapshot = connection.Runtime.DesiredLocalObjects();
            var furnishingRows = furnishings.Read(snapshot, place, connection.Service.SelfUserId, FurnitureName);
            var rows = SceneHere.Rows(
                snapshot.Where(state => state is ActorState),
                place,
                connection.Service.SelfUserId,
                FurnitureName,
                ActorName,
                connection.Service.OwnerDisplayName);
            rows = rows.Concat(SceneHere.HumanRows(
                Core.Actors.Humans.HumanActorsHere.In(connection.Runtime.HumanActors.Read(), place),
                connection.Service.SelfUserId)).ToArray();
            var (actorRows, _) = SceneHere.Split(rows);
            var combined = actorRows.Concat(furnishingRows);
            DrawFilter(combined);
            ImGui.Separator();
            PanelWidgets.Heading("Actors",$"{actorRows.Count} / {ActorCapacityPolicy.ActiveMaximumActorsPerScene}");
            DrawRows(menu, "##scene-here-actors", actorRows, actorsFollow, actorSearch, "Search actors");
            ImGui.Separator();
            PanelWidgets.Heading(FurnishingsTitle,SceneHere.FurnishingCounts(furnishingRows));
            DrawRows(menu, "##scene-here-furnishings", furnishingRows, furnishingsFollow, furnishingSearch, "Search furniture and lights");
            DrawEditor(combined);
        }
        DrawNotDrawn();
    }

    /// <summary>
    /// The selected object's editor is in Object controls; this
    /// tab draws one line for it, and Open in its tab.
    /// </summary>
    private void DrawEditor(IEnumerable<SceneHereRow> rows)
    {
        var selected = selection.Selected;
        var row = rows.FirstOrDefault(candidate => candidate.ObjectId == selected);
        ImGui.Spacing();
        if (row is null)
        {
            if (!ObjectControlsPlaceholder.Draw(selection))
                ImGui.TextDisabled("Select an object above to edit it.");
            return;
        }
        ImGui.Separator();
        ObjectControlsPlaceholder.Draw(selection);
        ImGui.SameLine();
        if (ImGui.SmallButton(OpenInTabLabel))
            navigation.RequestSelect(row.Tab, row.ObjectId);
        if (ImGui.IsItemHovered())
            ImGui.SetTooltip("Shows this object in its own tab.");
    }

    internal const string OpenInTabLabel = "Open in its tab";

    private void DrawFilter(IEnumerable<SceneHereRow> rows)
    {
        var before = filter.Choice;
        if (connection.Service.SelfUserId is not { IsValid: true } || rows.Any(row => !row.PlacedBy.IsValid))
        {
            filter.Choice = PlacedBy.Everyone;
            ImGui.TextDisabled("Showing everyone until placement information is available.");
        }
        else
        {
            ImGui.TextUnformatted("Placed by");
            foreach (var value in Enum.GetValues<PlacedBy>())
            {
                ImGui.SameLine();
                if (ImGui.RadioButton(value.ToString(), filter.Choice == value))
                    filter.Choice = value;
            }
        }
        if(actorSearch.Active || furnishingSearch.Active || filter.Choice!=PlacedBy.Everyone)
        {
            PanelWidgets.NextButton("Clear filters");
            if(ImGui.SmallButton("Clear filters"))
            {
                filter.Choice=PlacedBy.Everyone;
                actorSearch.Clear();
                furnishingSearch.Clear();
                actorsFollow.Recheck();
                furnishingsFollow.Recheck();
            }
        }
        if (before != filter.Choice)
        {
            actorsFollow.Recheck();
            furnishingsFollow.Recheck();
        }
    }

    private void DrawRows(ObjectRowMenu menu, string listId, IReadOnlyList<SceneHereRow> rows, ListFollow follow,
        SceneSearch search, string hint)
    {
        var total = rows.Count;
        var self = connection.Service.SelfUserId;
        var active = rows.FirstOrDefault(row => row.ObjectId == selection.Selected);
        bool Visible(SceneHereRow row) => filter.Accepts(row, self) && SceneFilter.Matches(row, search);
        if (follow == furnishingsFollow) menu.DrawVisibilitySummary();
        // Both lists share the saved sort setting. Give the popups independent IDs.
        using (ImRaii.PushId(listId))
        {
            if (follow == furnishingsFollow) menu.DrawSortButton();
            else menu.DrawOrder();
            search.Draw(listId,hint,compact:true);
        }
        if (search.Changed)
            follow.Recheck();
        if (active is not null && !Visible(active) && PanelWidgets.Reveal(active.Name, listId))
        {
            filter.Reveal(active, self, search);
            actorsFollow.Recheck();
            furnishingsFollow.Recheck();
        }
        if (search.Active || filter.Choice != PlacedBy.Everyone)
            rows = rows.Where(Visible).ToArray();
        if (rows.Count == 0)
        {
            ImGui.TextDisabled(total == 0 ? "Nothing in this category." : "No matches. Check search and placement filters.");
            return;
        }
        if (rows.Count < total)
            ImGui.TextDisabled($"{rows.Count} shown");
        var player = pose();
        var order = follow == actorsFollow ? actorOrder : furnishingOrder;
        rows = menu.Order(order, rows, player, row=>row.State?.CustomName ?? row.Name);
        var pitch = Row + ImGui.GetStyle().ItemSpacing.Y;
        var height = Math.Min(rows.Count, ActorWindow.VisibleRows) * pitch + ImGui.GetStyle().WindowPadding.Y * 2;
        using var list = ImRaii.Child(listId, new Vector2(-1, height), true);
        if (!list.Success)
            return;
        var chosen = selection.Selected;
        var at = -1;
        for (var index = 0; index < rows.Count; index++)
        {
            if (rows[index].ObjectId == chosen)
            {
                at = index;
                break;
            }
        }
        if (!order.PendingMembership &&
            follow.Due(selection.Changes, at, pitch, ImGui.GetScrollY(), height - ImGui.GetStyle().WindowPadding.Y * 2, awaitingRow: chosen.HasValue) is { } scroll)
            ImGui.SetScrollY(scroll);
        var status = connection.HumanShared?.HostStatus;
        VirtualList.Draw(rows.Count, Row, index =>
        {
            var row = rows[index];
            using var id = ImRaii.PushId(row.ObjectId.Value.ToString("N"));
            var isSelected = chosen == row.ObjectId;
            var stage = row.Kind == SceneHere.HumanKind && status is not null
                ? Core.Actors.Humans.HumanHostStatus.Short(status.Find(row.ObjectId))
                : null;
            var mine = self is { IsValid: true } && row.PlacedBy == self;
            var access = row.Tab == MainTab.Actors ? mine ? "Yours" : "Read only"
                : self is not { IsValid: true } ? "Shared" : mine ? "Shared Â· You" : "Shared Â· Other";
            var kind = stage ?? row.DisplayKind;
            var tip = $"{row.Name} Â· {SceneHere.KindText(row, stage)} Â· {row.Ownership}";
            if (row.State is FurnitureState furniture)
            {
                icons.Draw(connection.Resolver.Catalog.Find(furniture.FurnitureIdentity).Row?.IconId ?? 0, Row);
                ImGui.SameLine();
            }
            else if (row.State is LightState light)
            {
                PanelWidgets.LightSwatch(light, Row);
                var distance = player is null ? (float?)null : Vector3.Distance(player.Position, LightLocalObjectHost.PositionOf(light));
                kind = distance is { } d ? $"Light Â· {d:0.#} y Â· {light.Range:0.#} y range" : $"Light Â· {light.Range:0.#} y range";
                tip += $"\n{PanelWidgets.LightDetail(light, distance)} Â· {PanelWidgets.LightTooltip(light)}";
            }
            if (row.State is { } state && menu.Row(state, isSelected, row.Name, kind, access, Row, tip, PanelWidgets.Category(row.Kind)))
                selection.Select(isSelected ? null : row.ObjectId);
        });
    }

    /// <summary>
    /// Furniture, lights and actors not drawn on this client, by kind
    /// (permanently unsupported, being retried, or failed after the retries).
    /// With a failed entry, Retry all scene objects starts a fresh attempt for
    /// everything at this place (the whole-domain reset a location change does).
    /// </summary>
    private void DrawNotDrawn()
    {
        var reports = connection.Objects.Unsupported;
        var omitted = Math.Max(0, connection.Furniture.TerminalCount - connection.Furniture.Unsupported.Count);
        if (reports.Count == 0 && omitted == 0)
            return;
        ImGui.Spacing();
        ImGui.TextColored(Bad, $"Warning Â· Not drawn on this client ({reports.Count + omitted})");
        if (!ImGui.CollapsingHeader("Rendering details and retry")) return;
        foreach (var report in reports)
        {
            var color = report.Kind == LocalObjectReportKind.Retrying ? Waiting : Bad;
            ImGui.TextColored(color, $"{SceneHere.ReportName(report, CreatureName)}:");
            ImGui.SameLine();
            ImGui.TextWrapped(report.Reason);
        }
        if (omitted > 0) ImGui.TextDisabled($"{omitted} more furnishings could not be drawn.");
        if (!connection.Furniture.HasFailure && !SceneHere.OffersRetry(reports))
            return;
        using (ImRaii.Disabled(!connection.Gizmo.View.CanEdit))
        {
            if (ImGui.Button("Retry all scene objects"))
                connection.RetryAllSceneObjects();
        }
        if (ImGui.IsItemHovered(ImGuiHoveredFlags.AllowWhenDisabled))
            ImGui.SetTooltip(SceneHere.RetryTooltip);
    }

    private string FurnitureName(FurnitureState furniture) =>
        connection.Resolver.Catalog.Find(furniture.FurnitureIdentity).Row?.Name ?? furniture.FurnitureIdentity;

    private string ActorName(ActorState actor) =>
        connection.ActorCatalog.TryGet(actor.BNpcBaseId, out var entry) ? entry.DisplayName : $"Creature #{actor.BNpcBaseId}";

    private string? CreatureName(uint baseId) =>
        connection.ActorCatalog.TryGet(baseId, out var entry) ? entry.DisplayName : null;
}
