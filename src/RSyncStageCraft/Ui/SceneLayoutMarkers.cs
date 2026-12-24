using System.Numerics;
using Dalamud.Bindings.ImGui;
using RSyncStageCraft.Core.Connection;
using RSyncStageCraft.Core.Furniture;

namespace RSyncStageCraft.Ui;

internal sealed partial class SceneToolsPanel
{
    private static void DrawMarkers(LayoutGeometry.Marker[] markers, Vector3[] outline, Vector3 pivot)
    {
        if (!FurnitureGizmoOverlay.TryReadCamera(out var camera))
        {
            ImGui.TextDisabled("Camera unavailable. World markers are hidden.");
            return;
        }

        var draw = ImGui.GetBackgroundDrawList();
        var blue = ImGui.GetColorU32(new Vector4(.2f, .88f, 1, .95f));
        var gold = ImGui.GetColorU32(Warning);
        var white = ImGui.GetColorU32(Vector4.One);
        var dark = ImGui.GetColorU32(new Vector4(.01f, .04f, .08f, .95f));
        void Stroke(Vector2 a, Vector2 b, uint color, float width)
        {
            draw.AddLine(a, b, dark, width + 2);
            draw.AddLine(a, b, color, width);
        }
        bool Visible(Vector3 position, out Vector2 screen)
        {
            if (!GizmoCameraMath.TryProject(camera, position, out screen)) return false;
            var p = screen - camera.ViewportPosition;
            return p.X >= 0 && p.Y >= 0 && p.X <= camera.ViewportSize.X && p.Y <= camera.ViewportSize.Y;
        }

        void Edge(int from, int to)
        {
            if (outline[from] != outline[to] &&
                Visible(outline[from], out var a) && Visible(outline[to], out var b))
            {
                Stroke(a, b, blue, 2);
                draw.AddCircleFilled(a, 4, dark, 8);
                draw.AddCircleFilled(a, 2, blue, 8);
            }
        }

        for (int i = 0; i < 4; i++)
        {
            var next = (i + 1) % 4;
            Edge(i, next);
            Edge(i, i + 4);
            Edge(i + 4, next + 4);
        }

        // Limit draw-list growth on full-capacity layouts. Counts and extents always use every entry.
        var stride = (markers.Length + 511) / 512;
        for (int i = 0; i < markers.Length; i += stride)
        {
            var (position, tip) = markers[i];
            if (!Visible(position, out var p)) continue;
            if (tip.HasValue)
            {
                draw.AddCircleFilled(p, 3, blue, 8);
                if (!Visible(tip.Value, out var end)) continue;
                Stroke(p, end, blue, 2);
                if ((end - p).LengthSquared() > 64)
                {
                    var v = Vector2.Normalize(end - p);
                    var wing = new Vector2(v.Y, -v.X) * 4;
                    draw.AddTriangleFilled(end, end - v * 7 + wing, end - v * 7 - wing, blue);
                }
            }
            else
            {
                draw.AddRectFilled(p - new Vector2(6), p + new Vector2(6), dark);
                draw.AddRectFilled(p - new Vector2(5), p + new Vector2(5), gold);
            }
        }
        if (Visible(pivot, out var pivotPoint))
        {
            var x = new Vector2(12, 0);
            var y = new Vector2(0, 12);
            Stroke(pivotPoint - x, pivotPoint + x, white, 3);
            Stroke(pivotPoint - y, pivotPoint + y, white, 3);
        }
        if (stride > 1) ImGui.TextDisabled("Markers sampled. Bounds include all origins.");
    }
}
