using RSyncStageCraft.Core.Protocol;

namespace RSyncStageCraft.Ui;

/// <summary>Cache only the sorted and searched rows. Distances and drawing status stay live.</summary>
internal sealed class PlacedFurnitureRows
{
    private IReadOnlyList<AuthoritativeObjectState>? snapshot;
    private SceneLocation location;
    private AuthoritativeObjectState[] all = [];
    private AuthoritativeObjectState[] shown = [];
    private string query = string.Empty;

    internal int Total => all.Length;
    internal int Lights { get; private set; }

    internal AuthoritativeObjectState[] Read(IReadOnlyList<AuthoritativeObjectState> source, SceneLocation place,
        string search, Func<AuthoritativeObjectState, bool> matches)
    {
        // The receiver replaces its immutable list on every visible mutation.
        if (!ReferenceEquals(snapshot, source) || location != place)
        {
            all = source.Where(state => state is FurnitureState or LightState && state.Location == place)
                .OrderBy(state => state is LightState ? 1 : 0)
                .ThenBy(state => state.ObjectId.Value).ToArray();
            Lights = all.Count(state => state is LightState);
            location = place;
            snapshot = source;
            query = string.Empty;
            shown = all;
        }
        if (!string.Equals(query, search, StringComparison.OrdinalIgnoreCase))
        {
            shown = search.Length == 0 ? all : all.Where(matches).ToArray();
            query = search;
        }
        return shown;
    }
}
