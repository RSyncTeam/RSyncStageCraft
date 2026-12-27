using System.Numerics;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface.Utility.Raii;
using RSyncStageCraft.Core.Protocol;

namespace RSyncStageCraft.Ui;

/// <summary>Shared layout for the searchable lists. Draw names literally, including ImGui ID separators.</summary>
internal static class PanelWidgets
{
    internal static Vector4 Category(string kind) => kind switch
    {
        SceneHere.HumanKind => AppearanceTools.Sky,
        SceneHere.ActorKind => new(.73f,.9f,.65f,1),
        SceneHere.LightKind => AppearanceTools.Gold,
        SceneHere.FurnitureKind => new(.84f,.79f,1,1),
        _ => Vector4.One
    };

    // Keep the whole count visible at high font scales, even if it needs its own line.
    internal static float CountOffset(float width,float used,float count,float gap) =>
        width >= used+gap+count ? width-count : -1;

    internal static void Heading(string title,string count,string? tip=null)
    {
        var start=ImGui.GetCursorPosX();
        var left=ImGui.GetCursorScreenPos().X;
        var width=ImGui.GetContentRegionAvail().X;
        ImGui.TextUnformatted(title);
        if (tip!=null) HumanLookControls.Info(tip);
        var offset=CountOffset(width,ImGui.GetItemRectMax().X-left,ImGui.CalcTextSize(count).X,
            ImGui.GetStyle().ItemSpacing.X);
        if (offset>=0) ImGui.SameLine(start+offset);
        ImGui.TextDisabled(count);
    }

    internal static void PickerSize()
    {
        var size = Vector2.Min(new Vector2(UiText.Scaled(400), UiText.Scaled(320)), ImGui.GetMainViewport().Size * .9f);
        ImGui.SetNextWindowSize(size, ImGuiCond.Always);
    }

    internal static void NextButton(string label)
    {
        var width = ImGui.CalcTextSize(label).X + ImGui.GetStyle().FramePadding.X * 2 + ImGui.GetStyle().ItemSpacing.X;
        if (ImGui.GetItemRectMax().X + width <= ImGui.GetCursorScreenPos().X + ImGui.GetContentRegionAvail().X)
            ImGui.SameLine();
    }

    internal static string Shorten(string text, int length)
    {
        if (length >= text.Length)
            return text;
        length = Math.Max(0, length);
        if (length > 0 && char.IsHighSurrogate(text[length - 1]))
            --length;
        return text[..length] + "…";
    }

    private static string Fit(string text, float width)
    {
        if (ImGui.CalcTextSize(text).X <= width)
            return text;
        var lo = 0;
        var hi = text.Length;
        while (hi - lo > 1)
        {
            var length = (lo + hi) / 2;
            if (ImGui.CalcTextSize(Shorten(text, length)).X <= width)
                lo = length;
            else
                hi = length;
        }
        return Shorten(text, lo);
    }

    internal static bool Row(bool selected, string name, string middle, string right, float height, string? tooltip = null, bool actions = false, Vector4? categoryColor=null)
    {
        var start = ImGui.GetCursorPos();
        var width = ImGui.GetContentRegionAvail().X;
        var clicked = ImGui.Selectable("##row", selected, ImGuiSelectableFlags.None, new Vector2(0, height));
        if (!ImGui.IsItemVisible())
            return clicked;
        var end = ImGui.GetCursorPos();
        var hovered = ImGui.IsItemHovered();
        var gap = ImGui.GetStyle().ItemSpacing.X;
        var first = width * .46f;
        var last = width * .72f;
        if (hovered)
        {
            var text = tooltip ?? $"{name} · {middle} · {right}";
            ImGui.SetTooltip(actions ? text + "\nRight-click for actions." : text);
        }
        var y = start.Y + Math.Max(0, (height - ImGui.GetTextLineHeight()) / 2);
        ImGui.SetCursorPos(new Vector2(start.X, y));
        ImGui.TextUnformatted(Fit(name, first - gap));
        ImGui.SetCursorPos(new Vector2(start.X + first, y));
        if (categoryColor is { } tint) ImGui.TextColored(tint,Fit(middle,last-first-gap));
        else ImGui.TextUnformatted(Fit(middle, last - first - gap));
        ImGui.SetCursorPos(new Vector2(start.X + last, y));
        ImGui.TextUnformatted(Fit(right, width - last - 1));
        ImGui.SetCursorPos(end);
        return clicked;
    }

    internal static bool Reveal(string name, string id)
    {
        using var scope = ImRaii.PushId(id);
        var width = ImGui.GetContentRegionAvail().X;
        var label = $"Hidden by filter: {name}";
        ImGui.TextUnformatted(Fit(label, width - UiText.Scaled(140)));
        if (ImGui.IsItemHovered())
            ImGui.SetTooltip(label);
        NextButton("Show selected");
        return ImGui.SmallButton("Show selected");
    }

    internal static string LightDetail(LightState light, float? distance)
    {
        var range = $"{light.Range:0.##} y range";
        return distance is { } d ? $"{d:0.0} y away · {range}" : range;
    }

    internal static string LightTooltip(LightState light) =>
        $"RGB {light.Color.R:0.##}, {light.Color.G:0.##}, {light.Color.B:0.##} · Brightness {light.Intensity:0.##}";

    internal static void LightSwatch(LightState light, float height)
    {
        var start = ImGui.GetCursorScreenPos();
        var c = light.Color;
        var inset = height * .15f;
        ImGui.GetWindowDrawList().AddRectFilled(start + new Vector2(inset), start + new Vector2(height - inset),
            ImGui.GetColorU32(new Vector4(c.R, c.G, c.B, 1f)), 3);
        ImGui.Dummy(new Vector2(height));
        if (ImGui.IsItemHovered())
            ImGui.SetTooltip(LightTooltip(light));
        ImGui.SameLine();
    }

    internal static void Usage(string label, long used, long limit)
    {
        if (Fraction(used, limit) is { } value)
            ImGui.ProgressBar(value, new Vector2(-1, ImGui.GetTextLineHeightWithSpacing()), label);
        else
            ImGui.TextDisabled("Usage unavailable");
    }

    internal static float? Fraction(long used, long limit) =>
        used < 0 || limit <= 0 ? null : Math.Clamp((float)used / limit, 0f, 1f);
}

/// <summary>Routine confirmations expire. Uncertain results and refusals stay visible.</summary>
internal sealed record ActionFeedback(string Text, long? Until)
{
    internal static ActionFeedback? Create(string? text, bool success, long now) =>
        text is null ? null : new(text, success ? now + 5000 : null);

    internal bool Visible(long now) => Until is null || now < Until;
}
