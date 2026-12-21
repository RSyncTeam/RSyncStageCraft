using RSyncStageCraft.Core.Furniture;
using RSyncStageCraft.Core.Protocol;

namespace RSyncStageCraft.Tests;

public sealed class SupportedPickerTests
{
    [Fact]
    public void IncrementalResultsAreFilteredAtEveryStepAndPreserveSilentFavorites()
    {
        var rows = Enumerable.Range(1, 16).Select(i => new FurnitureCatalogRow(
            i % 2 == 0 ? FurnitureSource.Outdoor : FurnitureSource.Indoor, (uint)i, (ushort)i, $"Table {i:D2}")).ToArray();
        var assets = new FakeFurnitureAssets();
        foreach (var row in rows.Skip(1)) assets.AddSingleModel(row);
        var silent = rows[1];
        var path = FurnitureModelPaths.Layout(silent.Source, silent.ModelKey);
        assets.Layouts[path] = [.. assets.Layouts[path], FakeFurnitureAssets.Helper("Sound") with
            { Kind = FurnitureLayoutInstanceKind.Sound }];
        var resolver = new FurnitureSupportResolver(new FurnitureCatalog(rows), assets);
        var browser = new FurnitureCatalogBrowser(resolver);
        Assert.Empty(browser.Rows);
        Assert.False(browser.Select(rows[0]));
        var favorites = new HashSet<string> { rows[0].Identity, silent.Identity };
        browser.SetFilter("table", FurnitureSourceFilter.All, favorites);
        while (browser.Remaining > 0)
        {
            var before = browser.Remaining;
            browser.Advance();
            Assert.InRange(before - browser.Remaining, 1, 4);
            Assert.DoesNotContain(rows[0], browser.Rows);
        }
        Assert.Equal(silent, Assert.Single(browser.Rows));
        Assert.True(browser.Select(silent));
        Assert.True(resolver.Resolve(silent.Identity).SoundUnavailable);
        Assert.True(browser.SoundUnavailable(silent.Identity));
        Assert.False(browser.Select(rows[0]));
        Assert.Equal(silent, browser.Selected);
        Assert.Equal(2, favorites.Count);
        browser.SetFilter("", FurnitureSourceFilter.Indoor);
        Assert.Equal(7, browser.Rows.Count);
        browser.SetFilter("", FurnitureSourceFilter.Outdoor);
        Assert.Equal(8, browser.Rows.Count);
        browser.SetFilter("01", FurnitureSourceFilter.All);
        Assert.Empty(browser.Rows);
        browser.SetFilter("", FurnitureSourceFilter.All);
        Assert.Equal(15, browser.Rows.Count);
        browser.Advance();
        Assert.Equal(16, assets.LayoutReads);
        Assert.Equal(16, resolver.Catalog.Count);
    }

    private sealed class Delayed(FakeFurnitureAssets assets, ManualResetEventSlim entered,
        ManualResetEventSlim release) : IFurnitureAssetReader
    {
        public bool FileExists(string path) => assets.FileExists(path);
        public IReadOnlyList<FurnitureLayoutInstance>? ReadLayout(string path)
        {
            entered.Set();
            return release.Wait(TimeSpan.FromSeconds(10)) ? assets.ReadLayout(path) : null;
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void SlowCatalogueReadsStayOffDrawAndPublishOnlyWhileActive(bool unload)
    {
        var rows = Enumerable.Range(1, 8).Select(i => new FurnitureCatalogRow(
            FurnitureSource.Indoor, (uint)i, (ushort)i, $"Table {i}")).ToArray();
        var files = new FakeFurnitureAssets();
        foreach (var row in rows) files.AddSingleModel(row);
        using var entered = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        using var browser = new FurnitureCatalogBrowser(new FurnitureSupportResolver(
            new FurnitureCatalog(rows), new Delayed(files, entered, release)));
        var last = rows[^1];
        try
        {
            browser.Poll(last.Identity, false);
            Assert.True(entered.Wait(TimeSpan.FromSeconds(5)));
            for (var i = 0; i < 100; i++) browser.Poll();
            Assert.False(browser.Select(last));
            Assert.Empty(browser.Rows);
            browser.SetFilter("Table", FurnitureSourceFilter.All, new HashSet<string> { last.Identity });
        }
        finally { release.Set(); }
        if (unload)
        {
            browser.Dispose();
            browser.Poll();
            Assert.Empty(browser.Rows);
            Assert.Null(browser.Inspected(last.Identity));
            Assert.Equal(1, files.LayoutReads);
            return;
        }
        Assert.True(SpinWait.SpinUntil(() =>
        {
            browser.Poll(last.Identity, false);
            return browser.Select(last);
        }, TimeSpan.FromSeconds(5)));
        Assert.Empty(browser.Rows);
        Assert.True(SpinWait.SpinUntil(() =>
        {
            browser.Poll();
            return browser.Remaining == 0;
        }, TimeSpan.FromSeconds(5)));
        Assert.Equal(last, Assert.Single(browser.Rows));
        browser.SetFilter("", FurnitureSourceFilter.All);
        Assert.Equal(rows, browser.Rows);
        Assert.Equal(last, browser.Selected);
        Assert.Equal(rows.Length, files.LayoutReads);
    }

    private sealed class Racing(FurnitureCatalogRow row, bool firstSucceeds) : IFurnitureAssetReader
    {
        internal Action OnFirstRead = null!;
        private int reads;
        internal int FileChecks;
        public bool FileExists(string path) { FileChecks++; return true; }
        public IReadOnlyList<FurnitureLayoutInstance>? ReadLayout(string path)
        {
            var first = Interlocked.Increment(ref reads) == 1;
            if (first) OnFirstRead();
            return first == firstSucceeds ?
                [FakeFurnitureAssets.Model(FurnitureModelPaths.MainModel(row.Source, row.ModelKey))] : null;
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task SpawnAndConcurrentScanUseTheSamePublishedDecision(bool scanSucceeds)
    {
        var row = new FurnitureCatalogRow(FurnitureSource.Indoor, 1, 1, "Table");
        var files = new Racing(row, scanSucceeds);
        var resolver = new FurnitureSupportResolver(new FurnitureCatalog([row]), files);
        using var release = new ManualResetEventSlim();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        files.OnFirstRead = () => { entered.SetResult(); release.Wait(TimeSpan.FromSeconds(10)); };
        var scan = Task.Run(() => resolver.Resolve(row.Identity));
        FurnitureSupport spawn;
        try
        {
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            spawn = resolver.Resolve(row.Identity);
        }
        finally { release.Set(); }
        Assert.Equal(!scanSucceeds, spawn.IsSupported);
        Assert.Same(spawn, await scan);
        Assert.Same(spawn, resolver.Resolve(row.Identity));
    }

    [Fact]
    public void InterruptedCatalogueReadCannotCacheAPartialPlan()
    {
        var row = new FurnitureCatalogRow(FurnitureSource.Indoor, 1, 1, "Table");
        using var shutdown = new CancellationTokenSource();
        var files = new Racing(row, true) { OnFirstRead = shutdown.Cancel };
        var resolver = new FurnitureSupportResolver(new FurnitureCatalog([row]), files);
        Assert.Throws<OperationCanceledException>(() => resolver.Resolve(row.Identity, shutdown.Token));
        Assert.Equal(0, files.FileChecks);
        Assert.Equal(FurnitureSupportStatus.LayoutUnreadable, resolver.Resolve(row.Identity).Status);
    }
}
