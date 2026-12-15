using Dalamud.Plugin;
using Dalamud.Plugin.Services;
using RSyncStageCraft.Core.Actors.Humans;
using PenumbraApiVersion = Penumbra.Api.IpcSubscribers.ApiVersion;
using PenumbraConvertTextureFile = Penumbra.Api.IpcSubscribers.ConvertTextureFile;
using PenumbraTextureType = Penumbra.Api.Enums.TextureType;

namespace RSyncStageCraft.Adapters;

/// <summary>
/// The one conversion call, through the pinned generated
/// subscriber (Penumbra.Api 5.15.1, label <c>Penumbra.ConvertTextureFile</c>):
/// <c>ConvertTextureFile(input, output, Bc7Tex, mipMaps: true)</c>, always with
/// a separate output path in RSC's own workspace, never a Penumbra mod file.
/// It is invoked on the framework thread, as the capture's other reads are;
/// its task ends when Penumbra's conversion has finished or failed, and
/// cannot be cancelled. Nothing else of Penumbra is written or changed.
/// </summary>
internal sealed class PenumbraTextureConverter : IHumanTextureConverter
{
    private readonly IFramework framework;
    private readonly PenumbraApiVersion version;
    private readonly PenumbraConvertTextureFile convert;

    internal PenumbraTextureConverter(IDalamudPluginInterface pluginInterface, IFramework framework)
    {
        ArgumentNullException.ThrowIfNull(pluginInterface);
        this.framework = framework ?? throw new ArgumentNullException(nameof(framework));
        version = new PenumbraApiVersion(pluginInterface);
        convert = new PenumbraConvertTextureFile(pluginInterface);
    }

    /// <summary>The same gate as <see cref="PenumbraDependencyAdapter"/>, and the conversion subscriber must be valid.</summary>
    public string? Unavailable()
    {
        try
        {
            if (!version.Valid || !convert.Valid)
                return "Penumbra's texture conversion is not available (Penumbra is not loaded, or does not offer it)";
            var (breaking, feature) = version.Invoke();
            return breaking == PenumbraDependencyAdapter.RequiredBreakingVersion && feature >= PenumbraDependencyAdapter.MinimumFeatureVersion
                ? null
                : "this Penumbra version is not supported for texture conversion";
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            return $"Penumbra's texture conversion could not be checked ({exception.GetType().Name})";
        }
    }

    public Task Start(string inputFile, string outputFile)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(inputFile);
        ArgumentException.ThrowIfNullOrWhiteSpace(outputFile);
        if (string.Equals(Path.GetFullPath(inputFile), Path.GetFullPath(outputFile), StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException("the output must be a separate file", nameof(outputFile));
        // A throw inside the call faults the returned task; the caller's native hold ends with it either way.
        return framework.RunOnFrameworkThread<Task>(() => convert.Invoke(inputFile, outputFile, PenumbraTextureType.Bc7Tex, true)).Unwrap();
    }
}
