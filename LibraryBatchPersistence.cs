using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Persistence;
using Microsoft.Extensions.Logging;

namespace Lift;

internal sealed class LibraryBatchPersistence(IItemPersistenceService inner, ILogger<LibraryBatchPersistence> logger) : IItemPersistenceService
{
    private const int BatchSize = 500;

    public void SaveItems(IReadOnlyList<BaseItem> items, CancellationToken cancellationToken)
    {
        if (items.Count <= BatchSize || !AreOwned(items))
        {
            inner.SaveItems(items, cancellationToken);
            return;
        }
        logger.LogInformation("Lift library save: splitting {Count} items into batches of {BatchSize}", items.Count, BatchSize);
        foreach (var batch in items.Chunk(BatchSize))
        {
            cancellationToken.ThrowIfCancellationRequested();
            inner.SaveItems(batch, cancellationToken);
        }
    }

    private bool AreOwned(IReadOnlyList<BaseItem> items)
    {
        try
        {
            var root = Plugin.Current?.Configuration.Root;
            if (string.IsNullOrWhiteSpace(root)) return false;
            var prefix = Path.GetFullPath(Path.Combine(root, "Pilot")) + Path.DirectorySeparatorChar;
            var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
            return items.All(item => Path.IsPathFullyQualified(item.Path ?? "") &&
                Path.GetFullPath(item.Path!).StartsWith(prefix, comparison));
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException) { return false; }
    }

    public void DeleteItem(params IReadOnlyList<Guid> ids) => inner.DeleteItem(ids);
    public Task SaveImagesAsync(BaseItem item, CancellationToken cancellationToken = default) => inner.SaveImagesAsync(item, cancellationToken);
    public Task ReattachUserDataAsync(BaseItem item, CancellationToken cancellationToken) => inner.ReattachUserDataAsync(item, cancellationToken);
    public void UpdateInheritedValues() => inner.UpdateInheritedValues();
}
