using MediaBrowser.Model.Tasks;
using System.Diagnostics;
using System.Net.Http.Json;
using System.Text.Json.Nodes;
using System.Xml.Linq;
using System.Text.RegularExpressions;

namespace Lift;

public sealed class Pilot(MediaBrowser.Controller.Library.ILibraryMonitor monitor) : IScheduledTask
{
    public string Key => "LiftPilot";
    public string Name => "Lift · Пробный импорт до 1 000 произведений";
    public string Category => "Lift";
    public string Description => "Семь категорий в подкаталоге Pilot. Без скачивания изображений и субтитров.";
    public IEnumerable<TaskTriggerInfo> GetDefaultTriggers() => [];

    internal record CategoryDef(string Folder, string Api, int Count, bool Series);
    internal static readonly CategoryDef[] Categories = [
        new("Movies","films",745,false), new("Cartoons","cartoons",30,false),
        new("Series","series",180,true), new("TVShows","tvshows",9,true),
        new("CartoonSeries","cartoon_series",17,true), new("AnimeMovies","anime_films",5,false),
        new("AnimeSeries","anime_series",14,true)
    ];

    internal static async Task<JsonNode> Read(string endpoint, string[]? ids, CancellationToken ct)
    {
        for(int attempt=0;;attempt++)
        {
            await Task.Delay(attempt==0 ? 250 : 2000*attempt,ct);
            try
            {
                if(ids==null) return await Source.Get(endpoint,ct);
                using var r=await Source.Http.PostAsJsonAsync("https://api.llff.ws/"+endpoint,new {ids},ct);
                r.EnsureSuccessStatusCode();
                return (await r.Content.ReadFromJsonAsync<JsonNode>(ct))!;
            }
            catch(Exception e) when (attempt<3 && !ct.IsCancellationRequested && e is HttpRequestException or TaskCanceledException) {}
        }
    }

    public Task ExecuteAsync(IProgress<double> progress,CancellationToken ct) =>
        Sync.Run(true,progress,ct,monitor);
}
