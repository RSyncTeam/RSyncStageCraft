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

    private readonly FurniturePickerCache? cache;
    private Task<FurnitureHint[]?>? loading;
    private Task? saving;
    private FurnitureHint[]? hints;
    private bool changedHints;
    private bool discardBatch;
    private readonly Dictionary<string, int> listedHints = new(StringComparer.Ordinal);

    internal FurnitureCatalogBrowser(FurnitureSupportResolver resolver, FurniturePickerCache cache) : this(resolver)
    {
        if (catalog.Count is > 0 and <= FurnitureSupportResolver.MaximumCachedResults)
        {
            this.cache = cache;
            loading = Task.Run(() => cache.Read(catalog));
        }
    }

    internal void Rescan()
    {
        if (stopping || resolver == null) return;
        discardBatch = pending != null;
        resolver.Rescan();
        inspected.Clear();
        listedHints.Clear();
        eligible.Clear();
        visible.Clear();
        silent.Clear();
        Selected = null;
        checkedRows = 0;
        dirty = true;
        if (cache != null)
        {
            hints = new FurnitureHint[catalog.Count];
            changedHints = true;
        }
    }

    private static FurnitureHint Classify(FurnitureSupport support) => support switch
    {
        { IsSupported: true } => support.SoundUnavailable ? FurnitureHint.Silent : FurnitureHint.Visible,
        // Missing nested files and malformed layouts can also produce Multipart.
        // Persist a negative only when a complete model plan proves the exclusion.
        { Status: FurnitureSupportStatus.Multipart, Parts.Count: > 1 } or
        { Status: FurnitureSupportStatus.RuntimeUnavailable } => FurnitureHint.Hidden,
        _ => FurnitureHint.Unknown,
    };

    private void Save()
    {
        if (!changedHints || cache == null || hints == null || saving is { IsCompleted: false }) return;
        var snapshot = hints.ToArray();
        changedHints = false;
        saving = Task.Run(() => cache.Save(catalog, snapshot));
    }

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
        if (loading is { IsCompleted: true })
        {
            var loaded = loading.GetAwaiter().GetResult();
            loading = null;
            hints ??= loaded ?? new FurnitureHint[catalog.Count];
        }
        if (pending != null)
        {
            if (!pending.IsCompleted) return;
            var finished = pending;
            pending = null;
            var results = finished.GetAwaiter().GetResult();
            if (discardBatch)
            {
                discardBatch = false;
            }
            else foreach (var (identity, result) in results)
            {
                inspected.TryAdd(identity, result);
                // A rechecked selection can invalidate a previously listed hint.
                if (!listedHints.Remove(identity, out var index)) continue;
                var row = catalog.Rows[index];
                if (!result.IsSupported)
                {
                    eligible.Remove(row);
                    visible.Remove(row);
                }
                if (result.IsSupported && result.SoundUnavailable) silent.Add(identity);
                else silent.Remove(identity);
                Remember(index, Classify(result));
            }
        }
        scan &= loading == null;
        if (scan)
        {
            var start = Stopwatch.GetTimestamp();
            for (var i = 0; i < (hints == null ? 4 : 128) && Remaining > 0; i++)
            {
                var row = catalog.Rows[checkedRows];
                if (inspected.TryGetValue(row.Identity, out var result))
                    Publish(row, result);
                else if (hints != null && hints[checkedRows] != FurnitureHint.Unknown)
                {
                    if (hints[checkedRows] != FurnitureHint.Hidden) listedHints[row.Identity] = checkedRows;
                    Publish(row, hints[checkedRows]);
                }
                else break;
                if (Stopwatch.GetElapsedTime(start).TotalMilliseconds >= 1) break;
            }
            if (Remaining == 0) Save();
        }
        var urgent = priority != null && !inspected.ContainsKey(priority) && catalog.Find(priority).Row != null;
        if (!urgent && (!scan || Remaining == 0)) return;
        var work = new List<string>(4);
        if (urgent) work.Add(priority!);
        if (scan)
        {
            for (var i = checkedRows; i < Math.Min(checkedRows + (hints == null ? 4 : 128), catalog.Count) && work.Count < 4; i++)
            {
                if (hints != null && hints[i] != FurnitureHint.Unknown) continue;
                var id = catalog.Rows[i].Identity;
                if (!inspected.ContainsKey(id) && !work.Contains(id)) work.Add(id);
            }
        }
        if (work.Count == 0) return;
        var token = shutdown.Token;
        var generation = resolver.Generation;
        pending = Task.Run(() =>
        {
            var results = new List<(string, FurnitureSupport)>(work.Count);
            foreach (var id in work)
            {
                if (token.IsCancellationRequested) break;
                try { results.Add((id, resolver.Resolve(id, token, generation))); }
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
        try
        {
            pending?.GetAwaiter().GetResult();
            loading?.GetAwaiter().GetResult();
            saving?.GetAwaiter().GetResult();
            Save();
            saving?.GetAwaiter().GetResult();
        }
        catch (Exception ex) when (ex is not OutOfMemoryException) { /* Observe abandoned batch. */ }
        finally
        {
            pending = null;
            shutdown.Dispose();
        }
    }

    private void Publish(FurnitureCatalogRow row, FurnitureSupport support)
    {
        var hint = Classify(support);
        Remember(checkedRows, hint);
        Publish(row, hint);
    }

    private void Remember(int index, FurnitureHint hint)
    {
        if (hints == null || hints[index] == hint) return;
        hints[index] = hint;
        changedHints = true;
    }

    private void Publish(FurnitureCatalogRow row, FurnitureHint hint)
    {
        checkedRows++;
        if (hint is not (FurnitureHint.Visible or FurnitureHint.Silent)) return;
        eligible.Add(row);
        if (hint == FurnitureHint.Silent) silent.Add(row.Identity);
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
