using Dalamud.Bindings.ImGui;
using Dalamud.Interface.Utility.Raii;

namespace RSyncStageCraft.Ui;

/// <summary>Each list owns its query. Filtering changes only the rows passed to the renderer.</summary>
internal sealed class SceneSearch
{
    private string input = string.Empty;
    internal string Query { get; private set; } = string.Empty;
    internal bool Changed { get; private set; }
    internal bool Active => Query.Length > 0;

    internal bool Matches(string name, string? kind = null) =>
        name.Contains(Query, StringComparison.OrdinalIgnoreCase) ||
        kind?.Contains(Query, StringComparison.OrdinalIgnoreCase) == true;

    internal void Set(string text)
    {
        input = text;
        var next = input.Trim();
        Changed = !string.Equals(Query, next, StringComparison.OrdinalIgnoreCase);
        Query = next;
    }

    internal void Clear() => Set(string.Empty);

    internal void Draw(string id, string hint, bool compact=false)
    {
        using var scope = ImRaii.PushId(id);
        var style = ImGui.GetStyle();
        var reserve = compact ? ImGui.GetFrameHeight()+style.ItemSpacing.X : ImGui.CalcTextSize("Clear").X + 2 * style.FramePadding.X + style.ItemSpacing.X;
        ImGui.SetNextItemWidth(Math.Max(1, ImGui.GetContentRegionAvail().X - reserve));
        Changed = false;
        if (ImGui.InputTextWithHint("##search", hint, ref input, 96))
            Set(input);
        ImGui.SameLine();
        using (ImRaii.Disabled(input.Length == 0))
            if (compact ? AppearanceTools.Icon(Dalamud.Interface.FontAwesomeIcon.Times,"clear","Clear search") : ImGui.Button("Clear"))
                Clear();
    }

    internal static string Empty(int total, string whenEmpty) =>
        total == 0 ? whenEmpty : "No matches. Clear the search or try another name.";
}
