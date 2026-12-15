using Dalamud.Plugin;
using Penumbra.Api.Enums;
using PenumbraRedrawObject = Penumbra.Api.IpcSubscribers.RedrawObject;

namespace RSyncStageCraft.Adapters;

/// <summary>
/// Redraw my character. Penumbra's <c>RedrawObject</c>, bound
/// for one call only: the local player's own object index, with
/// <see cref="RedrawType.Redraw"/>. Constructed only by the catalogue run and
/// called only by its redraw step, once per owner press, on the framework
/// thread, after the player is re-checked. No other object is redrawn, no
/// redraw of everything, no redraw event is subscribed, nothing is captured
/// after it, and nothing is retried. A call throws when Penumbra does not
/// answer; the step reports it.
/// </summary>
internal sealed class PlayerRedrawIpc
{
    private readonly PenumbraRedrawObject redraw;

    internal PlayerRedrawIpc(IDalamudPluginInterface pluginInterface)
    {
        ArgumentNullException.ThrowIfNull(pluginInterface);
        redraw = new PenumbraRedrawObject(pluginInterface);
    }

    /// <summary>One redraw of the given object (the caller passes only the local player's index).</summary>
    internal void Redraw(ushort objectIndex) => redraw.Invoke(objectIndex, RedrawType.Redraw);
}
