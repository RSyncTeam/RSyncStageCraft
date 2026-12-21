using System.Runtime.CompilerServices;
using RSyncStageCraft.Core.Protocol;

namespace RSyncStageCraft.Ui;

/// <summary>Keyed by the receiver's immutable list. Never retain an old scene after its list is released.</summary>
internal sealed class SceneFurnishingCache
{
    private readonly ConditionalWeakTable<IReadOnlyList<AuthoritativeObjectState>, Entry> cache = new();
    private sealed record Entry(SceneLocation Place, RscUserId? Self, IReadOnlyList<SceneHereRow> Rows);

    internal IReadOnlyList<SceneHereRow> Read(IReadOnlyList<AuthoritativeObjectState> source,
        SceneLocation here, RscUserId? self, Func<FurnitureState, string> name)
    {
        if (cache.TryGetValue(source, out var previous) && previous.Place == here && previous.Self == self)
            return previous.Rows;
        var rows = SceneHere.Rows(source.Where(x => x is FurnitureState or LightState),
            here, self, name, _ => string.Empty, _ => null);
        cache.AddOrUpdate(source, new(here, self, rows));
        return rows;
    }
}
