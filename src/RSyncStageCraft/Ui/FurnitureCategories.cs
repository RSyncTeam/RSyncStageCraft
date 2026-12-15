using Dalamud.Plugin.Services;
using Lumina.Excel.Sheets;
using RSyncStageCraft.Core.Furniture;
using RSyncStageCraft.Core.Protocol;

namespace RSyncStageCraft.Ui;

/// <summary>Optional, localized picker metadata. This never participates in identity or placement.</summary>
internal sealed class FurnitureCategories
{
    private readonly Dictionary<(FurnitureSource, uint), string> labels = new();

    internal string? For(FurnitureCatalogRow row) => labels.GetValueOrDefault((row.Source, row.ItemId));

    internal static FurnitureCategories Load(IDataManager data)
    {
        var result = new FurnitureCategories();
        try
        {
            foreach (var row in data.GetExcelSheet<FurnitureCatalogItemList>())
                if (row.Category.TryGetValue(out var category))
                    result.Add(FurnitureSource.Indoor, row.Item.RowId, category.Category.ExtractText());
            foreach (var row in data.GetExcelSheet<YardCatalogItemList>())
                if (row.Category.TryGetValue(out var category))
                    result.Add(FurnitureSource.Outdoor, row.Item.RowId, category.Category.ExtractText());
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            Plugin.LogSink.Routine($"Furniture categories unavailable ({ex.GetType().Name}).");
        }
        return result;
    }

    private void Add(FurnitureSource source, uint itemId, string category)
    {
        if (itemId != 0 && !string.IsNullOrWhiteSpace(category))
            labels.TryAdd((source, itemId), category.Trim());
    }
}
