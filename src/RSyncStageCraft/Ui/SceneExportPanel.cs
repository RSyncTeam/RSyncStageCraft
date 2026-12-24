using System.Numerics;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface.Utility.Raii;
using RSyncStageCraft.Core.Connection;
using RSyncStageCraft.Core.Protocol;

namespace RSyncStageCraft.Ui;

internal sealed partial class SceneToolsPanel
{
    private readonly SceneSearch exportSearch = new();
    private readonly SceneFurnishingCache exportCache = new();
    private readonly List<SceneHereRow> visibleRows = [];
    private LayoutPivot pivot;
    private RscObjectId? pivotMember;
    private int hiddenAtPreview;
    private string saveName = "";

    private void DrawSaveName()
    {
        ImGui.TextUnformatted("File name");
        ImGui.SameLine();
        ImGui.SetNextItemWidth(-1);
        ImGui.InputTextWithHint("##scene-name", "Name your layout", ref saveName, 255);
        ImGui.TextDisabled("Destination: Scene folder");
        ImGui.Separator();
    }

    private void DrawExport()
    {
        ImGui.TextUnformatted("Save furnishings and point lights");
        DrawSaveName();
        void ScopeButton(string label, LayoutScope value)
        {
            if (!ImGui.RadioButton(label, scope == value) || scope == value) return;
            scope = value;
            pivot = value == LayoutScope.Nearby ? LayoutPivot.Player : LayoutPivot.Center;
            pivotMember = null;
            message = "";
        }
        ScopeButton("Entire location", LayoutScope.Location);
        ImGui.SameLine();
        ScopeButton("Nearby", LayoutScope.Nearby);
        ImGui.SameLine();
        ScopeButton("Selected", LayoutScope.Selection);

        var snapshot = connection.Runtime.DesiredLocalObjects();
        var player = LayoutPlayer(pose(), here);
        var rows = exportCache.Read(snapshot, here, connection.Service.SelfUserId,
            item => connection.Resolver.Catalog.Find(item.FurnitureIdentity).Row?.Name ?? item.FurnitureIdentity);
        if (scope == LayoutScope.Selection)
        {
            if (selection.Selected is { } current && rows.Any(r => r.ObjectId == current))
            {
                if (ImGui.SmallButton(selected.Contains(current) ? "Remove current" : "Add current selection"))
                    ToggleMember(current);
                ImGui.SameLine();
            }
            if (ImGui.SmallButton("Reset selection"))
            {
                selected.Clear();
                pivotMember = null;
            }
        }
        if (scope == LayoutScope.Nearby)
            ImGui.InputFloat("Radius (yalms, 3D)", ref radius, 1, 5, "%.1f");

        ImGui.TextUnformatted("Pivot");
        ImGui.SameLine();
        if (ImGui.RadioButton("Center", pivot == LayoutPivot.Center)) pivot = LayoutPivot.Center;
        ImGui.SameLine();
        if (ImGui.RadioButton("Me", pivot == LayoutPivot.Player)) pivot = LayoutPivot.Player;
        ImGui.SameLine();
        if (ImGui.RadioButton("Included object", pivot == LayoutPivot.Member)) pivot = LayoutPivot.Member;

        bool Included(SceneHereRow row) => row.State != null &&
            LayoutExport.Included(row.State, here, scope, selected, player, radius);
        bool showRows = scope == LayoutScope.Selection || pivot == LayoutPivot.Member;
        if (showRows)
            exportSearch.Draw("export-search", "Find furnishings and lights");
        visibleRows.Clear();
        int count = 0, filtered = 0;
        string? pivotName = null;
        foreach (var row in rows)
        {
            bool included = Included(row);
            bool matches = !showRows || exportSearch.Matches(row.Name, row.Ownership);
            if (included)
            {
                count++;
                if (!matches) filtered++;
                if (row.ObjectId == pivotMember)
                    pivotName = DescribeRow(row);
            }
            if (showRows && matches && (scope == LayoutScope.Selection || included)) visibleRows.Add(row);
        }
        if (showRows)
        {
            var height = ImGui.GetFrameHeight();
            using var list = ImRaii.Child("##export-rows", new Vector2(-1,
                (height + ImGui.GetStyle().ItemSpacing.Y) * 5 + ImGui.GetStyle().WindowPadding.Y * 2), true);
            if (list.Success)
            {
                if (visibleRows.Count == 0) ImGui.TextDisabled("No matching objects.");
                VirtualList.Draw(visibleRows.Count, height, index =>
                {
                    var row = visibleRows[index];
                    using var id = ImRaii.PushId(row.ObjectId.Value.ToString("N"));
                    bool included = Included(row);
                    if (scope == LayoutScope.Selection)
                    {
                        if (ImGui.Checkbox("##include", ref included)) ToggleMember(row.ObjectId);
                        ImGui.SameLine();
                    }
                    if (pivot == LayoutPivot.Member)
                    {
                        using (ImRaii.Disabled(!included))
                            if (ImGui.RadioButton("##pivot", row.ObjectId == pivotMember)) pivotMember = row.ObjectId;
                        if (ImGui.IsItemHovered()) ImGui.SetTooltip("Use this object as the layout pivot.");
                        ImGui.SameLine();
                    }
                    ImGui.TextUnformatted(DescribeRow(row));
                });
            }
        }
        ImGui.TextUnformatted(filtered == 0 ? $"{count} included" : $"{count} included · {filtered} outside search");
        if (scope == LayoutScope.Selection && selected.Count > count)
            ImGui.TextColored(Warning, "An item is gone. Reset the selection before saving.");
        if (pivot == LayoutPivot.Member)
        {
            if (pivotName == null) ImGui.TextWrapped("Choose an included object as pivot.");
            else ImGui.TextWrapped($"Pivot · {pivotName}");
        }
        if (pivot == LayoutPivot.Player) ImGui.TextWrapped("The file will include your exact in-game position.");
        if (ImGui.Button("Preview"))
        {
            export = LayoutExport.Prepare(here, snapshot, scope, selected, player, radius, pivot, pivotMember);
            if (export == null)
            {
                message = "No valid export. Check your selection, pivot and radius.";
                return;
            }
            hiddenAtPreview = export.Members.Count(s => connection.Runtime.IsHidden(s.ObjectId));
            geometry = new(export.File.Original, export.File.Anchor);
            message = "";
        }
        ImGui.SameLine();
        if (ImGui.Button("Cancel"))
        {
            exporting = false;
            message = "";
        }
    }

    private string DescribeRow(SceneHereRow row)
    {
        var p = LayoutExport.Position(row.State!);
        var hidden = connection.Runtime.IsHidden(row.ObjectId) ? " · Hidden" : "";
        return $"{row.Name} · {p.X:0.#}, {p.Y:0.#}, {p.Z:0.#} · {row.Ownership}{hidden}";
    }

    private void ToggleMember(RscObjectId id)
    {
        if (selected.Remove(id))
        {
            if (pivotMember == id) pivotMember = null;
        }
        else if (selected.Count < ProtocolLimits.MaximumObjectsPerSnapshot)
            selected.Add(id);
    }

    private bool ValidateExport()
    {
        if (export != null && export.Matches(connection.Runtime.DesiredLocalObjects(), selected)) return true;
        Dismiss();
        message = "The objects changed. Check the selection and preview again before saving.";
        return false;
    }
}
