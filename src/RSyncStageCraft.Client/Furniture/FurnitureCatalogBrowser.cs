using System.Diagnostics;

namespace RSyncStageCraft.Core.Furniture;

/// <summary>
/// The catalogue list's state: an optional name filter, an indoor/outdoor
/// filter, the matching rows in name order and the selected row. The list
/// grows as compatible entries are found and is rebuilt on filter changes.
/// The unfiltered constructor is for catalogue inspection. The selection survives filtering, so the
/// selected item's properties stay visible while the list changes.
/// </summary>
public sealed class FurnitureCatalogBrowser : IDisposable
{
    private readonly FurnitureCatalog catalog;

    public FurnitureCatalogBrowser(FurnitureCatalog catalog)
    {
        this.catalog = catalog ?? throw new ArgumentNullException(nameof(catalog));
        Rows = catalog.Rows;
    }

    private readonly FurnitureSupportResolver? resolver;
    private readonly List<FurnitureCatalogRow> eligible = [];
    private readonly List<FurnitureCatalogRow> visible = [];
    private readonly HashSet<string> silent = new(StringComparer.Ordinal);
    public bool SoundUnavailable(string identity) => silent.Contains(identity);
    private int checkedRows;
    private bool dirty;

    public FurnitureCatalogBrowser(FurnitureSupportResolver resolver) : this((resolver ?? throw new ArgumentNullException(nameof(resolver))).Catalog)
    {
        this.resolver = resolver;
        Rows = visible.AsReadOnly();
    }

    public int Remaining => resolver == null ? 0 : catalog.Count - checkedRows;

    // Only the owner thread publishes rows, changes selection or reads filters.
    // The worker gets immutable identities and the read-only game file resolver.
    private readonly Dictionary<string, FurnitureSupport> inspected = new(StringComparer.Ordinal);
    private Task<(string Identity, FurnitureSupport Support)[]>? pending;
    private readonly CancellationTokenSource shutdown = new();
    private bool stopping;

    public FurnitureSupport? Inspected(string identity) => inspected.GetValueOrDefault(identity);

    public void Poll(string? priority = null, bool scan = true)
    {
        if (stopping || resolver == null) return;
        if (pending != null)
        {
            if (!pending.IsCompleted) return;
            var finished = pending;
            pending = null;
            foreach (var (identity, result) in finished.GetAwaiter().GetResult())
                inspected.TryAdd(identity, result);
        }
        if (scan)
        {
            for (var i = 0; i < 4 && Remaining > 0; i++)
            {
                var row = catalog.Rows[checkedRows];
                if (!inspected.TryGetValue(row.Identity, out var result)) break;
                Publish(row, result);
            }
        }
        var urgent = priority != null && !inspected.ContainsKey(priority) && catalog.Find(priority).Row != null;
        if (!urgent && (!scan || Remaining == 0)) return;
        var work = new List<string>(4);
        if (urgent) work.Add(priority!);
        if (scan)
        {
            for (var i = checkedRows; i < Math.Min(checkedRows + 4, catalog.Count) && work.Count < 4; i++)
            {
                var id = catalog.Rows[i].Identity;
                if (!inspected.ContainsKey(id) && !work.Contains(id)) work.Add(id);
            }
        }
        if (work.Count == 0) return;
        var token = shutdown.Token;
        pending = Task.Run(() =>
        {
            var results = new List<(string, FurnitureSupport)>(work.Count);
            foreach (var id in work)
            {
                if (token.IsCancellationRequested) break;
                try { results.Add((id, resolver.Resolve(id, token))); }
                catch (OperationCanceledException) when (token.IsCancellationRequested) { break; }
                catch (Exception ex) when (ex is not OutOfMemoryException)
                {
                    // A malformed asset must not abort the rest of the batch or plugin shutdown.
                    results.Add((id, new FurnitureSupport(FurnitureSupportStatus.LayoutUnreadable)));
                }
            }
            return results.ToArray();
        });
    }

    public void Dispose()
    {
        if (stopping) return;
        stopping = true;
        shutdown.Cancel();
        // Drain the current read before releasing plugin services. Never publish after unload.
        try { pending?.GetAwaiter().GetResult(); }
        catch (Exception ex) when (ex is not OutOfMemoryException) { /* Observe abandoned batch. */ }
        finally
        {
            pending = null;
            shutdown.Dispose();
        }
    }

    private void Publish(FurnitureCatalogRow row, FurnitureSupport support)
    {
        checkedRows++;
        if (!support.IsSupported) return;
        eligible.Add(row);
        if (support.SoundUnavailable) silent.Add(row.Identity);
        if (Matches(row)) visible.Add(row);
    }

    // Synchronous inspection for offline callers only.
    public void Advance()
    {
        if (stopping || pending != null || resolver == null || Remaining == 0) return;
        var start = Stopwatch.GetTimestamp();
        for (var i = 0; i < 4 && Remaining > 0; i++)
        {
            var row = catalog.Rows[checkedRows];
            var support = resolver.Resolve(row.Identity);
            inspected.TryAdd(row.Identity, support);
            Publish(row, support);
            if (Stopwatch.GetElapsedTime(start).TotalMilliseconds >= 1) break;
        }
    }

    private bool Matches(FurnitureCatalogRow row) =>
        (Source == FurnitureSourceFilter.All || (Source == FurnitureSourceFilter.Indoor) ==
            (row.Source == Protocol.FurnitureSource.Indoor)) &&
        row.Name.Contains(Text, StringComparison.OrdinalIgnoreCase) &&
        (favorites == null || favorites.Contains(row.Identity));

    private IReadOnlySet<string>? favorites;

    public void RefreshFavorites() => dirty = true;

    public string Text { get; private set; } = string.Empty;

    public FurnitureSourceFilter Source { get; private set; } = FurnitureSourceFilter.All;

    /// <summary>The rows matching the current filters, in name order.</summary>
    public IReadOnlyList<FurnitureCatalogRow> Rows { get; private set; }

    public FurnitureCatalogRow? Selected { get; private set; }

    /// <summary>
    /// Applies new filters. Returns true when the list was recomputed, false
    /// when nothing that affects it changed (surrounding whitespace is ignored).
    /// </summary>
    public bool SetFilter(string? text, FurnitureSourceFilter source, IReadOnlySet<string>? favoritesOnly = null)
    {
        var normalized = text?.Trim() ?? string.Empty;
        if (!Enum.IsDefined(source))
            source = FurnitureSourceFilter.All;
        if (!dirty && string.Equals(normalized, Text, StringComparison.OrdinalIgnoreCase) && source == Source && ReferenceEquals(favorites, favoritesOnly))
            return false;
        Text = normalized;
        Source = source;
        favorites = favoritesOnly;
        dirty = false;
        if (resolver != null)
        {
            visible.Clear();
            foreach (var row in eligible)
                if (Matches(row)) visible.Add(row);
            return true;
        }
        var matches = catalog.Filter(normalized, source);
        Rows = favoritesOnly is null ? matches : matches.Where(r => favoritesOnly.Contains(r.Identity)).ToArray();
        return true;
    }

    /// <summary>
    /// Selects a row of this catalogue, or clears the selection with null.
    /// A row that is not in this catalogue (for example from older data) is
    /// refused and the selection is left unchanged.
    /// </summary>
    public bool Select(FurnitureCatalogRow? row)
    {
        if (row is null)
        {
            Selected = null;
            return true;
        }
        if (catalog.Find(row.Source, row.ItemId).Row != row || resolver != null && Inspected(row.Identity)?.IsSupported != true)
            return false;
        Selected = row;
        return true;
    }
}
