using System.Numerics;
using RSyncStageCraft.Core.Protocol;

namespace RSyncStageCraft.Core.Furniture;

// Local presentation only. Never create a shared light or accept an asset path from a peer.
public abstract record FurnitureVisual
{
    private FurnitureVisual() { }

    // Raw layout metadata. The numeric screening bound does not calibrate engine range.
    public sealed record Point(Vector3 Color, float Intensity, float Attenuation, bool Specular) : FurnitureVisual;
    public sealed record Effect(string Path, Vector4 Tint, float SoftFade, float NearStart, float NearEnd,
        float FarStart, float FarEnd, float ZCorrect) : FurnitureVisual;

    internal bool Eligible(IFurnitureAssetReader reader)
    {
        if (this is Point p)
            return Channel(p.Color.X) && Channel(p.Color.Y) && Channel(p.Color.Z) &&
                LightLimits.IsValidIntensity(p.Intensity) && LightLimits.IsValidRange(p.Attenuation);
        if (this is not Effect e || string.IsNullOrEmpty(e.Path) || e.Path.Length > 255 ||
            !e.Path.StartsWith("vfx/", StringComparison.OrdinalIgnoreCase) &&
            !e.Path.StartsWith("bgcommon/hou/", StringComparison.OrdinalIgnoreCase) ||
            !e.Path.EndsWith(".avfx", StringComparison.OrdinalIgnoreCase) ||
            e.Path.Any(c => !char.IsAsciiLetterOrDigit(c) && c is not ('/' or '_' or '-' or '.')) ||
            e.Path.Split('/').Any(s => s is "" or "." or "..") ||
            !Channel(e.Tint.X) || !Channel(e.Tint.Y) || !Channel(e.Tint.Z) || !Channel(e.Tint.W) ||
            !Distance(e.SoftFade) || !Distance(e.NearStart) || !Distance(e.NearEnd) ||
            !Distance(e.FarStart) || !Distance(e.FarEnd) || !Distance(MathF.Abs(e.ZCorrect)))
            return false;
        try { return reader.FileExists(e.Path); }
        catch (Exception ex) when (ex is not OutOfMemoryException) { return false; }
    }

    private static bool Channel(float v) => v is >= 0 and <= 1;
    private static bool Distance(float v) => v is >= 0 and <= FurnitureTransforms.MaximumCoordinate;
}

internal readonly record struct Attachment(FurnitureVisual Visual, Vector3 Offset, Quaternion Rotation, Vector3 Scale);

internal interface IFurnitureVisualBackend
{
    // A nonzero instance is owned, hidden and must be released exactly once.
    nint Create(FurnitureVisual visual);
    bool Apply(nint instance, FurnitureVisual visual, Vector3 position, Quaternion rotation, Vector3 scale);
    void Show(nint instance, FurnitureVisual visual);
    void Destroy(nint instance, FurnitureVisual visual);
}

// A backend must be verified independently for each category. Asset presence is insufficient.
internal readonly record struct VisualCapabilities(bool Effects, bool Lights,
    Func<string, bool>? VerifiedSilentEffect = null, bool CalibratedLight = false)
{
    internal bool Allows(FurnitureVisual visual) => visual switch
    {
        FurnitureVisual.Point => Lights && CalibratedLight,
        FurnitureVisual.Effect fx => Effects && VerifiedSilentEffect?.Invoke(fx.Path) == true,
        _ => false,
    };
}
