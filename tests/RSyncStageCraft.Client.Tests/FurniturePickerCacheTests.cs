using RSyncStageCraft.Core.Furniture;
using RSyncStageCraft.Core.Protocol;

namespace RSyncStageCraft.Tests;

public sealed class FurniturePickerCacheTests : IDisposable
{
    private static readonly FurnitureCatalogRow Chair = new(FurnitureSource.Outdoor, 15157, 1, "Chair");
    private readonly FurnitureCatalog catalog = new([Chair]);
    private readonly string folder = Directory.CreateTempSubdirectory("rsc-picker-").FullName;
    private FurniturePickerCache Cache => new(folder, "build", () => "assets");
    public void Dispose() => Directory.Delete(folder, recursive: true);

    private static void Scan(FurnitureCatalogBrowser browser, FurnitureCatalogRow? priority = null)
    {
        Assert.True(SpinWait.SpinUntil(() =>
        {
            browser.Poll(priority?.Identity);
            return browser.Remaining == 0 && (priority == null || browser.Inspected(priority.Identity) != null);
        }, TimeSpan.FromSeconds(10)));
    }

    [Fact]
    public void WarmListPreservesOrderingAndSilentFavoritesButRequiresFreshInspection()
    {
        var rows = Enumerable.Range(1, 512).Select(i => new FurnitureCatalogRow(
            FurnitureSource.Indoor, (uint)i, (ushort)i, $"Table {i:D3}")).ToArray();
        var all = new FurnitureCatalog(rows);
        var assets = new FakeFurnitureAssets();
        foreach (var row in rows) assets.AddSingleModel(row);
        var last = rows[^1];
        var path = FurnitureModelPaths.Layout(last.Source, last.ModelKey);
        assets.Layouts[path] = [.. assets.Layouts[path], FakeFurnitureAssets.Helper("sound") with
            { Kind = FurnitureLayoutInstanceKind.Sound }];
        using (var cold = new FurnitureCatalogBrowser(new FurnitureSupportResolver(all, assets), Cache))
            Scan(cold);
        using var warm = new FurnitureCatalogBrowser(new FurnitureSupportResolver(all, assets), Cache);
        Scan(warm);
        Assert.Equal(rows.Length, assets.LayoutReads);
        Assert.Equal(rows, warm.Rows);
        warm.SetFilter("Table", FurnitureSourceFilter.Indoor, new HashSet<string> { last.Identity });
        Assert.Equal(last, Assert.Single(warm.Rows));
        Assert.True(warm.SoundUnavailable(last.Identity));
        Assert.Null(warm.Inspected(last.Identity));
        Assert.False(warm.Select(last));
        Scan(warm, last);
        Assert.Equal(rows.Length + 1, assets.LayoutReads);
        Assert.True(warm.Select(last));
    }

    [Fact]
    public void RepairedLayoutIsRetriedAndManualScanRefreshesHiddenRows()
    {
        var assets = new FakeFurnitureAssets();
        using (var cold = new FurnitureCatalogBrowser(new FurnitureSupportResolver(catalog, assets), Cache))
            Scan(cold);
        assets.AddSingleModel(Chair);
        using var warm = new FurnitureCatalogBrowser(new FurnitureSupportResolver(catalog, assets), Cache);
        Scan(warm);
        Assert.True(warm.Select(Chair));
        assets.Layouts.Clear();
        warm.Rescan();
        Assert.Null(warm.Selected);
        Assert.Null(warm.Inspected(Chair.Identity));
        Scan(warm);
        Assert.Empty(warm.Rows);
        assets.AddSingleModel(Chair);
        warm.Rescan();
        Scan(warm);
        Assert.True(warm.Select(Chair));
    }

    [Fact]
    public void WarmPositiveCannotOverrideMultipartRejection()
    {
        Cache.Save(catalog, [FurnitureHint.Visible]);
        var assets = new FakeFurnitureAssets();
        assets.AddSingleModel(Chair);
        var path = FurnitureModelPaths.Layout(Chair.Source, Chair.ModelKey);
        var part = Assert.Single(assets.Layouts[path]);
        assets.Layouts[path] = [part, part];
        using var browser = new FurnitureCatalogBrowser(new FurnitureSupportResolver(catalog, assets), Cache);
        Scan(browser);
        Assert.Single(browser.Rows);
        Scan(browser, Chair);
        Assert.Empty(browser.Rows);
        Assert.False(browser.Select(Chair));
        Assert.Equal(FurnitureSupportStatus.Multipart, browser.Inspected(Chair.Identity)!.Status);
    }

    [Fact]
    public void IdentityModelBuildAndAssetChangesInvalidateHints()
    {
        Cache.Save(catalog, [FurnitureHint.Hidden]);
        Assert.Equal(FurnitureHint.Hidden, Assert.Single(Cache.Read(catalog)!));
        Assert.Null(Cache.Read(new FurnitureCatalog([Chair with { ModelKey = 2 }])));
        Assert.Null(Cache.Read(new FurnitureCatalog([Chair with { ItemId = 2 }])));
        Assert.Null(new FurniturePickerCache(folder, "changed", () => "assets").Read(catalog));
        Assert.Null(new FurniturePickerCache(folder, "build", () => "changed").Read(catalog));
        Assert.Null(new FurniturePickerCache(folder, "build", () => null).Read(catalog));
    }

    [Fact]
    public void CorruptAndTruncatedFilesFallBackToInspection()
    {
        Cache.Save(catalog, [FurnitureHint.Silent]);
        var path = Assert.Single(Directory.GetFiles(folder));
        var bytes = File.ReadAllBytes(path);
        bytes[^1] ^= 1;
        File.WriteAllBytes(path, bytes);
        Assert.Null(Cache.Read(catalog));
        File.WriteAllBytes(path, bytes[..12]);
        Assert.Null(Cache.Read(catalog));
        var assets = new FakeFurnitureAssets();
        assets.AddSingleModel(Chair);
        using var browser = new FurnitureCatalogBrowser(new FurnitureSupportResolver(catalog, assets), Cache);
        Scan(browser);
        Assert.True(browser.Select(Chair));
        Assert.False(browser.SoundUnavailable(Chair.Identity));
    }

    [Fact]
    public void CacheUnavailableDoesNotBlockSelection()
    {
        var assets = new FakeFurnitureAssets();
        assets.AddSingleModel(Chair);
        var attempts = 0;
        var unavailable = new FurniturePickerCache(folder, "build", () => ++attempts == 1 ? throw new IOException() : "assets");
        using (var browser = new FurnitureCatalogBrowser(new FurnitureSupportResolver(catalog, assets), unavailable))
        {
            Scan(browser);
            Assert.True(browser.Select(Chair));
        }
        Assert.Empty(Directory.GetFiles(folder));
    }
}
