using System.Numerics;
using RSyncStageCraft.Core.Furniture;

namespace RSyncStageCraft.Ui;

/// <summary>
/// How far RSC's gizmo reaches
/// on screen from its centre, with the rules of the ImGuizmo Dalamud pins
/// (lib/cimguizmo at 60c332cf, ImGuizmo at b32b8658). RSC draws it in World
/// mode at the default size, so the model is the target's translation only,
/// and its scale is ImGuizmo's screen factor: 0.1 clip units over the clip
/// length of the camera's right vector at the target, with the clip y divided
/// by the rectangle's width over its height. A segment of that length facing
/// the camera is therefore 5% of the viewport's width on screen, across or
/// up. The reach is the farthest projected point of what the operation draws,
/// plus the larger of its hit distance and its drawing beyond that point.
/// </summary>
internal static class GizmoScreenExtent
{
    /// <summary>
    /// ImGuizmo's default <c>mGizmoSizeClipSpace</c>. RSC never calls
    /// <c>SetGizmoSizeClipSpace</c>; ImGuizmo's context is shared with other
    /// plugins and has no getter for it, so another plugin's size is an
    /// assumption this cannot check.
    /// </summary>
    internal const float SizeClipSpace = 0.1f;

    /// <summary>A screen-facing screen-factor segment as a share of the viewport's width (half of the 2-unit clip width).</summary>
    internal const float WidthShare = SizeClipSpace / 2;

    /// <summary>The ring's radius in screen factors (<c>rotationDisplayFactor</c>).</summary>
    internal const float RingFactor = 1.2f;

    /// <summary>The outer corner of a plane handle, in screen factors along each of its two axes (<c>quadMax</c>).</summary>
    internal const float PlaneCorner = 0.8f;

    /// <summary>
    /// Past an arrow's tip: the hit test takes the pointer within 12 px of the
    /// axis, beyond the 6 px arrow head and the 3 px line.
    /// </summary>
    internal const float AxisMargin = 12f;

    /// <summary>Past a plane handle's corner: its hit area is the quad itself, outlined 1 px wide (with ImGui's anti-aliased fringe).</summary>
    internal const float PlaneMargin = 2f;

    /// <summary>Past the ring: the hit test takes the pointer within 8 px of it, beyond its 2 px line.</summary>
    internal const float RingMargin = 8f;

    /// <summary>ImGuizmo's operation bits RSC uses.</summary>
    internal const int TranslateX = 1, TranslateY = 2, TranslateZ = 4, RotateX = 8, RotateY = 16, RotateZ = 32;

    /// <summary>The widest operation RSC draws: arrows, plane handles and the vertical-axis ring (<see cref="GizmoModes.Operation"/>).</summary>
    internal const int AnyOperation = TranslateX | TranslateY | TranslateZ | RotateY;

    /// <summary>Points per ring when its reach is sampled.</summary>
    internal const int RingSamples = 128;

    private const float MinimumW = 1e-4f;

    /// <summary>
    /// The gizmo's reach in pixels from its projected centre, for the gizmo
    /// at <paramref name="target"/> with <paramref name="camera"/> (the same
    /// matrices and rectangle the overlays give ImGuizmo). Every axis is taken
    /// in both directions, because ImGuizmo flips an axis that points away.
    /// Null when the target or any point of the gizmo is at or behind the
    /// camera plane, or a value is not finite.
    /// </summary>
    internal static float? Radius(in GizmoCamera camera, Vector3 target, int operation)
    {
        if (!float.IsFinite(target.X) || !float.IsFinite(target.Y) || !float.IsFinite(target.Z) ||
            camera.ViewportSize.X < 1 || camera.ViewportSize.Y < 1 ||
            !Matrix4x4.Invert(camera.View, out var viewInverse))
            return null;
        var mvp = Matrix4x4.CreateTranslation(target) * camera.View * camera.Projection;
        if (Clip(mvp, Vector3.Zero) is not { } centerClip)
            return null;

        // GetSegmentLengthClipSpace(0, camera right): the model inverse of a
        // translation leaves a direction unchanged.
        var right = new Vector3(viewInverse.M11, viewInverse.M12, viewInverse.M13);
        if (Clip(mvp, right) is not { } rightClip)
            return null;
        var ratio = camera.ViewportSize.X / camera.ViewportSize.Y;
        var segment = rightClip - centerClip;
        segment.Y /= ratio;
        var factor = SizeClipSpace / segment.Length();
        if (!float.IsFinite(factor) || factor <= 0)
            return null;

        var center = Screen(camera, centerClip);
        var reach = 0f;
        for (var i = 0; i < 3; i++)
        {
            if ((operation & (TranslateX << i)) != 0)
            {
                foreach (var sign in Signs)
                {
                    if (Reach(camera, mvp, center, Axis(i) * sign * factor, AxisMargin) is not { } axis)
                        return null;
                    reach = MathF.Max(reach, axis);
                }
            }
            // A plane handle is drawn with the operation's two other axes (TRANSLATE_PLANS).
            var x = (i + 1) % 3;
            var y = (i + 2) % 3;
            if ((operation & (TranslateX << x)) != 0 && (operation & (TranslateX << y)) != 0)
            {
                foreach (var signX in Signs)
                foreach (var signY in Signs)
                {
                    var corner = (Axis(x) * signX + Axis(y) * signY) * PlaneCorner * factor;
                    if (Reach(camera, mvp, center, corner, PlaneMargin) is not { } plane)
                        return null;
                    reach = MathF.Max(reach, plane);
                }
            }
        }

        // DrawRotationGizmo: axis 0 is ROTATE_Z, 1 ROTATE_Y, 2 ROTATE_X, each the
        // circle (cos, sin, 0) with its components rotated by the axis index.
        for (var axis = 0; axis < 3; axis++)
        {
            if ((operation & (RotateZ >> axis)) == 0)
                continue;
            for (var sample = 0; sample < RingSamples; sample++)
            {
                var (sin, cos) = MathF.SinCos(MathF.Tau * sample / RingSamples);
                var point = RingPoint(axis, cos, sin) * factor * RingFactor;
                if (Reach(camera, mvp, center, point, RingMargin) is not { } ring)
                    return null;
                reach = MathF.Max(reach, ring);
            }
        }
        return float.IsFinite(reach) && reach > 0 ? reach : null;
    }

    /// <summary>
    /// ImGuizmo's ring point <c>(axisPos[axis], axisPos[(axis + 1) % 3], axisPos[(axis + 2) % 3])</c>
    /// for <c>axisPos = (cos, sin, 0)</c>: axis 1 (ROTATE_Y) is the horizontal circle (sin, 0, cos).
    /// </summary>
    internal static Vector3 RingPoint(int axis, float cos, float sin) => axis switch
    {
        0 => new Vector3(cos, sin, 0f),
        1 => new Vector3(sin, 0f, cos),
        _ => new Vector3(0f, cos, sin),
    };

    private static readonly float[] Signs = [1f, -1f];

    private static Vector3 Axis(int index) => index switch
    {
        0 => Vector3.UnitX,
        1 => Vector3.UnitY,
        _ => Vector3.UnitZ,
    };

    /// <summary>A gizmo point's screen distance from the centre plus a margin; null at or behind the camera plane.</summary>
    private static float? Reach(in GizmoCamera camera, Matrix4x4 mvp, Vector2 center, Vector3 local, float margin)
    {
        if (Clip(mvp, local) is not { } clip)
            return null;
        var distance = Vector2.Distance(Screen(camera, clip), center);
        return float.IsFinite(distance) ? distance + margin : null;
    }

    /// <summary>
    /// The reach without a camera: the same parts facing the camera, at the
    /// width share, as an orthographic camera with square pixels draws them.
    /// A perspective camera close to the target draws its nearer parts larger,
    /// which <see cref="Radius"/> measures.
    /// </summary>
    internal static float Fallback(float viewportWidth, int operation)
    {
        var unit = MathF.Max(0f, viewportWidth) * WidthShare;
        var reach = 0f;
        var translate = operation & (TranslateX | TranslateY | TranslateZ);
        if (translate != 0)
            reach = unit + AxisMargin;
        if (BitCount(translate) >= 2)
            reach = MathF.Max(reach, unit * PlaneCorner * MathF.Sqrt(2f) + PlaneMargin);
        if ((operation & (RotateX | RotateY | RotateZ)) != 0)
            reach = MathF.Max(reach, unit * RingFactor + RingMargin);
        return reach;
    }

    private static int BitCount(int value) => BitOperations.PopCount((uint)value);

    /// <summary>ImGuizmo's <c>TransformPoint</c> and divide by w; null at or behind the camera plane.</summary>
    private static Vector2? Clip(Matrix4x4 mvp, Vector3 local)
    {
        var clip = Vector4.Transform(new Vector4(local, 1f), mvp);
        if (!float.IsFinite(clip.W) || clip.W <= MinimumW)
            return null;
        var ndc = new Vector2(clip.X / clip.W, clip.Y / clip.W);
        return float.IsFinite(ndc.X) && float.IsFinite(ndc.Y) ? ndc : null;
    }

    /// <summary>ImGuizmo's <c>worldToPos</c> from a divided clip point.</summary>
    private static Vector2 Screen(in GizmoCamera camera, Vector2 ndc) => new(
        camera.ViewportPosition.X + (ndc.X * 0.5f + 0.5f) * camera.ViewportSize.X,
        camera.ViewportPosition.Y + (1f - (ndc.Y * 0.5f + 0.5f)) * camera.ViewportSize.Y);
}
