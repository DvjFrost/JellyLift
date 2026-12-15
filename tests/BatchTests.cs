using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Persistence;
using Microsoft.Extensions.Logging.Abstractions;

namespace MediaBrowser.Controller.Entities
{
    public record BaseItem(string Path);
}

namespace MediaBrowser.Controller.Persistence
{
    public interface IItemPersistenceService
    {
        void SaveItems(IReadOnlyList<BaseItem> items, CancellationToken token);
        void DeleteItem(params IReadOnlyList<Guid> ids) { }
        Task SaveImagesAsync(BaseItem item, CancellationToken token) => Task.CompletedTask;
        Task ReattachUserDataAsync(BaseItem item, CancellationToken token) => Task.CompletedTask;
        void UpdateInheritedValues() { }
    }
}

namespace Lift
{
    internal sealed class BatchTests : IItemPersistenceService
    {
        private readonly List<IReadOnlyList<BaseItem>> calls = [];
        public void SaveItems(IReadOnlyList<BaseItem> items, CancellationToken token) => calls.Add(items);

        internal static void Run()
        {
            var sink = new BatchTests();
            var service = new LibraryBatchPersistence(sink, NullLogger<LibraryBatchPersistence>.Instance);
            var root = Plugin.Current.Configuration.Root;
            var items = Enumerable.Range(1, 61360)
                .Select(i => new BaseItem(Path.Combine(root, "Pilot", "Movies", $"{i}.strm"))).ToArray();
            service.SaveItems(items, default);
            if (sink.calls.Count != 123 || sink.calls.Any(batch => batch.Count > 500) ||
                !sink.calls.SelectMany(batch => batch).SequenceEqual(items)) throw new Exception("batch order or size");
            sink.calls.Clear();
            items[500] = new BaseItem(Path.Combine(root, "Pilot-other", "movie.strm"));
            service.SaveItems(items, default);
            if (!ReferenceEquals(sink.calls.Single(), items)) throw new Exception("mixed library");
            Console.WriteLine("PASS 61,360 items, batch order, mixed library isolation");
        }
    }
}
