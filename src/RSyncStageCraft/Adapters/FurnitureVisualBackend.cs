using System.Numerics;
using RSyncStageCraft.Core.Furniture;

namespace RSyncStageCraft.Adapters;

/// <summary>
/// Structural plans are for catalogue inspection only. No proven native binding yet.
/// Require verified pool lifetime, readiness, activation, mute and destruction for effects,
/// and calibrated HDRI, attenuation and specular behavior for embedded lights.
/// </summary>
internal sealed class FurnitureVisualBackend : IFurnitureVisualBackend
{
    internal static VisualCapabilities Verified => default;

    public nint Create(FurnitureVisual visual) => 0;

    public bool Apply(nint instance, FurnitureVisual visual, Vector3 position, Quaternion rotation, Vector3 scale)
        => false;

    public void Show(nint instance, FurnitureVisual visual) =>
        throw new InvalidOperationException("No verified embedded visual binding.");

    public void Destroy(nint instance, FurnitureVisual visual) =>
        throw new InvalidOperationException("Unexpected embedded visual ownership.");
}
