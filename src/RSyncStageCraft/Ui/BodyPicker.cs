using System.Numerics;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface;
using Dalamud.Interface.Utility.Raii;
using RSyncStageCraft.Core.Protocol;

namespace RSyncStageCraft.Ui;

internal sealed partial class HumanActorsSection
{
    private readonly FurnitureIcons poseIcons;
    private static readonly string[] Categories = ["All", "Favorites", "Standing", "Sitting", "Sleeping"];
    internal static readonly (string Key, string Group, string Label)[] Choices =
    [
        ("idle", "Standing", "Standing idle"),
        ("stand1", "Standing", "Standing pose 1"),
        ("stand2", "Standing", "Standing pose 2"),
        ("stand3", "Standing", "Standing pose 3"),
        ("stand4", "Standing", "Standing pose 4"),
        ("stand5", "Standing", "Standing pose 5"),
        ("stand6", "Standing", "Standing pose 6"),
        ("ground", "Sitting", "Ground sit"),
        ("ground2", "Sitting", "Ground sit 2"),
        ("ground3", "Sitting", "Ground sit 3"),
        ("ground4", "Sitting", "Ground sit 4"),
        ("chair", "Sitting", "Chair sit"),
        ("chair2", "Sitting", "Chair sit 2"),
        ("chair3", "Sitting", "Chair sit 3"),
        ("chair4", "Sitting", "Chair sit 4"),
        ("chair5", "Sitting", "Chair sit 5"),
        ("sleep", "Sleeping", "Bed sleep"),
        ("sleep2", "Sleeping", "Bed sleep 2"),
        ("sleep3", "Sleeping", "Bed sleep 3")
    ];

    internal static string BodyName(string key) => Choices.FirstOrDefault(item => item.Key == key).Label ?? "Unavailable";
    private RscObjectId? pickerTarget;
    private long bodySession;
    private int lastDraw = -1;
    private string bodySearch = "";

    private void DrawBody(HumanSharedActorRun run, HumanActorState human, bool locked, string? reason)
    {
        int frame = ImGui.GetFrameCount();
        var session = connection.Service.SessionSerial;
        if (lastDraw != frame - 1 || pickerTarget != human.ObjectId || bodySession != session)
            pickerTarget = null;
        lastDraw = frame;
        if (!ImGui.TreeNode("Animation"))
        {
            pickerTarget = null;
            return;
        }
        try
        {
            ImGui.TextUnformatted(BodyName(human.BodyPose));
            if (run.PoseNotice(human.ObjectId) is { } warning) ImGui.TextWrapped(warning);
            else if (run.PoseHeightNote(human) is { } height) ImGui.TextDisabled(height);
            if (ImGui.Button("Animations..."))
            {
                bodySession = session;
                pickerTarget = human.ObjectId;
                bodySearch = "";
            }
            ImGui.SameLine();
            using (ImRaii.Disabled(locked || human.BodyPose == HumanBodyPose.Idle))
                if (ImGui.Button("Return to idle")) Submit(HumanBodyPose.Idle);
            if (locked) ImGui.TextWrapped(reason ?? "Finish the current edit first.");
            if (pickerTarget == null) return;
            DrawPicker(run, human, locked, reason, Submit);
        }
        finally { ImGui.TreePop(); }

        void Submit(string key)
        {
            if (key == human.BodyPose || !HumanBodyPose.IsKnown(key) || locked ||
                ImGui.IsMouseDoubleClicked(ImGuiMouseButton.Left) || Volatile.Read(ref pending) != 0 ||
                selection.Selected != human.ObjectId || connection.Service.SessionSerial != session ||
                connection.Service.Scenes.IsTargetBusy(human.ObjectId)) return;
            Send(run.SendPoseAsync(human, key), "Animation updated.", human.ObjectId);
        }
    }

    private void DrawPicker(HumanSharedActorRun run, HumanActorState human, bool locked, string? reason,
        Action<string> submit)
    {
        var config = connection.Configuration;
        var viewport = ImGui.GetMainViewport();
        var scale = UiText.Scaled(1);
        var maximum = viewport.Size * .98f;
        var minimum = Vector2.Min(maximum, new Vector2(335, 235) * scale);
        var size = config.BodyWindowSize is { } saved && float.IsFinite(saved.X) && float.IsFinite(saved.Y)
            ? new Vector2(saved.X, saved.Y) : new Vector2(480, 400) * scale;
        size = Vector2.Clamp(size, minimum, maximum);
        var origin = config.BodyWindowOrigin is { } old && float.IsFinite(old.X) && float.IsFinite(old.Y)
            ? new Vector2(old.X, old.Y) : viewport.Pos + (viewport.Size - size) / 2;
        ImGui.SetNextWindowPos(Vector2.Clamp(origin, viewport.Pos, viewport.Pos + viewport.Size - size), ImGuiCond.Appearing);
        ImGui.SetNextWindowSize(size, ImGuiCond.Appearing);
        ImGui.SetNextWindowSizeConstraints(minimum, maximum);
        var keep = true;
        var shown = ImGui.Begin("Animations###RSCBodyPoses", ref keep, ImGuiWindowFlags.NoCollapse | ImGuiWindowFlags.NoSavedSettings);
        try
        {
            if (!keep) { pickerTarget = null; return; }
            if (!shown) return;
            if (!ImGui.IsMouseDown(ImGuiMouseButton.Left))
            {
                var pos = ImGui.GetWindowPos();
                var extent = ImGui.GetWindowSize();
                if (config.BodyWindowOrigin is not { } prior || prior.X != pos.X || prior.Y != pos.Y ||
                    config.BodyWindowSize is not { } priorSize || priorSize.X != extent.X || priorSize.Y != extent.Y)
                {
                    config.BodyWindowOrigin = new(pos.X, pos.Y);
                    config.BodyWindowSize = new(extent.X, extent.Y);
                    connection.SaveBodyPreferences();
                }
            }
            ImGui.TextUnformatted($"{SceneHere.HumanLabel(human)} · {BodyName(human.BodyPose)}");
            if (locked) ImGui.TextWrapped(reason ?? "Finish the current edit first.");
            else ImGui.TextWrapped("Position the actor manually. Sitting and sleeping use the current position.");
            ImGui.SetNextItemWidth(-ImGui.GetFrameHeight() - ImGui.GetStyle().ItemSpacing.X);
            ImGui.InputTextWithHint("##pose-search", "Search animations", ref bodySearch, 96);
            ImGui.SameLine();
            if (AppearanceTools.Icon(FontAwesomeIcon.Times, "clear", "Clear search")) bodySearch = "";
            var category = Categories.Contains(config.BodyCategory) ? config.BodyCategory : "All";
            using (var left = ImRaii.Child("##groups", new Vector2(101 * scale, 0), true))
                if (left)
                    foreach (var name in Categories)
                        if (ImGui.Selectable(name, name == category))
                        {
                            config.BodyCategory = category = name;
                            connection.SaveBodyPreferences();
                        }
            ImGui.SameLine();
            using var right = ImRaii.Child("##choices", Vector2.Zero);
            if (!right) return;
            var favorites = config.FavoriteBodyPoses ??= [];
            var search = bodySearch.Trim();
            string? heading = null;
            foreach (var (key, group, label) in Choices.Concat(favorites.Where(k => !string.IsNullOrWhiteSpace(k) && !HumanBodyPose.IsKnown(k))
                .Select(k => (k, "Unavailable", "Unavailable favorite"))))
            {
                var favorite = favorites.Contains(key);
                if (category == "Favorites" ? !favorite : category != "All" && category != group && search.Length == 0)
                    continue;
                var (local, icon) = run.PoseDetails(key);
                if (search.Length != 0 && !($"{label} {group} {local}").Contains(search, StringComparison.OrdinalIgnoreCase))
                    continue;
                if (heading != group) ImGui.TextDisabled(heading = group);
                using var id = ImRaii.PushId(key);
                bool toggle;
                using (ImRaii.PushColor(ImGuiCol.Text, favorite ? AppearanceTools.Gold : ImGui.GetStyle().Colors[(int)ImGuiCol.Text]))
                    toggle = AppearanceTools.Icon(FontAwesomeIcon.Star, "star", favorite ? "Remove favorite" : "Add favorite");
                ImGui.SameLine();
                var h = ImGui.GetFrameHeight();
                if (icon != 0 && poseIcons.TryGet(icon) is { } texture) ImGui.Image(texture.Handle, new Vector2(h));
                else ImGui.Dummy(new Vector2(h));
                ImGui.SameLine();
                var available = HumanBodyPose.IsKnown(key) && (key == HumanBodyPose.Idle || run.HasPose(key));
                bool clicked;
                using (ImRaii.Disabled(!available || locked))
                    clicked = ImGui.Selectable(label, key == human.BodyPose, ImGuiSelectableFlags.None, new Vector2(0, h));
                var rightClick = ImGui.IsItemHovered(ImGuiHoveredFlags.AllowWhenDisabled) && ImGui.IsMouseClicked(ImGuiMouseButton.Right);
                HumanLookControls.ItemTooltip(!available ? "Unavailable on this client." :
                    locked ? reason ?? "Editing paused." : $"{label} {local}\nRight-click to toggle favorite.");
                if (toggle || rightClick)
                {
                    if (favorite) favorites.Remove(key); else favorites.Add(key);
                    connection.SaveBodyPreferences();
                    break;
                }
                if (clicked && available && !ImGui.IsWindowAppearing()) submit(key);
            }
            if (heading == null) ImGui.TextWrapped(category == "Favorites" ? "No matching favorites. Use a star to add one." : "No matching animations.");
        }
        finally { ImGui.End(); }
    }
}
