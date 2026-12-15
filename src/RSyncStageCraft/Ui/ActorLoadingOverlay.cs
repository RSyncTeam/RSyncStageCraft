using System.Numerics;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface.Utility;
using RSyncStageCraft.Core.Actors.Humans;
using RSyncStageCraft.Core.Appearance;
using RSyncStageCraft.Core.Furniture;
using RSyncStageCraft.Core.Location;
using RSyncStageCraft.Core.Protocol;

namespace RSyncStageCraft.Ui;

internal readonly record struct ActorLoadLabel(string Text, float? Fraction = null)
{
    internal static ActorLoadLabel? For(HumanHostObjectStatus? status) => status switch
    {
        null or { Refused: true } => null,
        { Kind: HumanHostStatusKind.Waiting, Queue: { } queue } => new($"Queued {queue.Position}/{queue.Count}"),
        { Kind: HumanHostStatusKind.Waiting } => new("Queued"),
        { Kind: HumanHostStatusKind.Preparing, Download: { } transfer }
            when transfer.Stage is AppearanceDownloadStage.Downloading or AppearanceDownloadStage.Verifying
                or AppearanceDownloadStage.Checking =>
            new(transfer.Short, transfer.Fraction is { } part ? (float)part : null),
        { Kind: HumanHostStatusKind.Preparing } => new("Preparing..."),
        { Kind: HumanHostStatusKind.Confirming } => new("Applying look..."),
        _ => null,
    };

    internal static ScreenRect? Place(Vector2 anchor, ScreenRect viewport, Vector2 size, float gap,
        IReadOnlyList<ScreenRect> used)
    {
        if (!viewport.Contains(anchor) || size.X > viewport.Size.X || size.Y > viewport.Size.Y)
            return null;
        var x = Math.Clamp(anchor.X - size.X / 2, viewport.Min.X, viewport.Max.X - size.X);
        for (var step = 0; step <= used.Count + 1; step++)
        {
            var offset = gap + (step / 2) * (size.Y + 2);
            var y = step % 2 == 0 ? anchor.Y - size.Y - offset : anchor.Y + offset;
            if (y < viewport.Min.Y || y + size.Y > viewport.Max.Y)
                continue;
            var box = ScreenRect.Of(new Vector2(x, y), size);
            var free = true;
            for (var i = 0; i < used.Count; i++)
            {
                var other = used[i];
                if (box.Min.X < other.Max.X && box.Max.X > other.Min.X &&
                    box.Min.Y < other.Max.Y && box.Max.Y > other.Min.Y)
                {
                    free = false;
                    break;
                }
            }
            if (free)
                return box;
        }
        return null;
    }
}

/// <summary>Draw-list primitives have no hit targets. No model, game object or world-space window is created.</summary>
internal sealed class ActorLoadingOverlay
{
    private readonly List<ScreenRect> occupied = new();
    private SceneLocation? location;
    private RscSceneId? scene;
    private GizmoCamera? projection;

    internal void Draw(PluginConnection connection, SceneLocation here,
        IReadOnlyList<AuthoritativeObjectState> desired, IReadOnlyCollection<RscObjectId> excluded)
    {
        occupied.Clear();
        projection = null;
        if (connection.CurrentSuppression.Suppressed)
            return;
        if (here != location)
        {
            location = here;
            scene = LocationScenes.SceneFor(here);
        }
        if (scene is null)
            return;

        if (connection.HumanShared?.HostStatus is { Objects.Count: > 0 } status)
        {
            var humans = connection.Runtime.HumanActors.Read().Humans;
            for (var i = 0; i < humans.Count; i++)
            {
                var human = humans[i];
                if (human.SceneId == scene && ActorLoadLabel.For(status.Find(human.ObjectId)) is { } label)
                    DrawAt(new Vector3(human.Position.X, human.Position.Y, human.Position.Z), label);
            }
        }
        for (var i = 0; i < desired.Count; i++)
        {
            if (desired[i] is ActorState actor && actor.Location == here &&
                !excluded.Contains(actor.ObjectId) && !connection.Objects.IsDrawn(actor.ObjectId))
                DrawAt(FurnitureLocalObjectHost.ToVector(actor.Position), new ActorLoadLabel("Loading actor..."));
        }
    }

    private void DrawAt(Vector3 world, ActorLoadLabel label)
    {
        if (projection is null)
        {
            if (!FurnitureGizmoOverlay.TryReadCamera(out var current))
                return;
            projection = current;
        }
        var camera = projection.Value;
        if (!GizmoCameraMath.TryProject(camera, world, out var anchor))
            return;
        var scale = ImGuiHelpers.GlobalScale;
        var padding = new Vector2(8, 4) * scale;
        var size = ImGui.CalcTextSize(label.Text) + padding * 2;
        if (label.Fraction.HasValue)
        {
            size.X = MathF.Max(size.X, 128 * scale);
            size.Y += 6 * scale;
        }
        var viewport = ScreenRect.Of(camera.ViewportPosition, camera.ViewportSize);
        if (ActorLoadLabel.Place(anchor, viewport, size, 12 * scale, occupied) is not { } box)
            return;
        occupied.Add(box);
        var draw = ImGui.GetBackgroundDrawList();
        draw.AddRectFilled(box.Min, box.Max, ImGui.GetColorU32(new Vector4(0.04f, 0.05f, 0.08f, 0.90f)), 5 * scale);
        draw.AddText(box.Min + padding, ImGui.GetColorU32(Vector4.One), label.Text);
        if (label.Fraction is not { } fraction)
            return;
        var min = new Vector2(box.Min.X + padding.X, box.Max.Y - 7 * scale);
        var end = new Vector2(box.Max.X - padding.X, box.Max.Y - 4 * scale);
        draw.AddRectFilled(min, end, ImGui.GetColorU32(new Vector4(0.3f, 0.32f, 0.36f, 1)));
        if (fraction > 0)
            draw.AddRectFilled(min, new Vector2(min.X + (end.X - min.X) * fraction, end.Y),
                ImGui.GetColorU32(new Vector4(0.25f, 0.8f, 1f, 1f)));
    }
}
