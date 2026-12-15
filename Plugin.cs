using MediaBrowser.Common.Configuration;
using MediaBrowser.Common.Plugins;
using MediaBrowser.Model.Plugins;
using MediaBrowser.Model.Serialization;
using MediaBrowser.Model.Tasks;
using System.Text.Json.Nodes;
using System.Xml.Linq;
using System.Net;

namespace Lift;

public sealed class Settings : BasePluginConfiguration
{
    public string EnabledCategories { get; set; } = "films,cartoons,series,tvshows,cartoon_series,anime_films,anime_series";
    public string Codec { get; set; } = "h264";
    public int Height { get; set; } = 720;
    public DeviceLimit[] DeviceLimits {get;set;}=[];
    public string VoicePriorities {get;set;}="";
    public bool RememberVoice {get;set;}=true;
    public int Port { get; set; } = 8096;
    public string Root { get; set; } = "";
    public int Workers { get; set; } = 2;
    public bool AutoTmdb { get; set; } = true;
    public bool AllowFull { get; set; }
    public bool IncludeNewTitles { get; set; }
    public bool Subtitles { get; set; } = true;
}

public sealed class Plugin : BasePlugin<Settings>, IHasWebPages
{
    public static Plugin Current { get; private set; } = null!;
    public Plugin(IApplicationPaths paths, IXmlSerializer xml) : base(paths, xml)
    {
        Current = this;
        if (string.IsNullOrWhiteSpace(Configuration.Root))
            Configuration.Root = Path.Combine(paths.DataPath, "Lift");
    }
    public override string Name => "Lift";
    public override Guid Id => new("e3f58d9c-274a-4c32-9802-3d2c6c244672");
    public IEnumerable<PluginPageInfo> GetPages() =>
        [new() { Name = "Lift", EmbeddedResourcePath = "Lift.settings.html" }];
}

internal static class Source
{
    internal static readonly HttpClient Http = new(new HttpClientHandler {
        AutomaticDecompression = DecompressionMethods.All, AllowAutoRedirect = false
    }) { Timeout = TimeSpan.FromSeconds(25) };

    internal static async Task<JsonNode> Get(string path, CancellationToken ct) =>
        JsonNode.Parse(await Http.GetStringAsync("https://api.llff.ws/" + path, ct))!;
}

public sealed class Import : IScheduledTask
{
    public string Name => "Lift · Обновить тестовую медиатеку";
    public string Key => "LiftSample";
    public string Category => "Lift";
    public string Description => "Один фильм и первый сезон тестового сериала";
    public IEnumerable<TaskTriggerInfo> GetDefaultTriggers() => [];
    public async Task ExecuteAsync(IProgress<double> progress, CancellationToken ct)
    {
        var c = Plugin.Current.Configuration;
        foreach (int id in new[] {383,94190})
        {
            var info = await Source.Get($"info/{id}", ct);
            var list = await Source.Get($"playlist?id={id}", ct);
            bool show = list["seasons"] != null;
            string title = info["name"]!.ToString();
            string year = info["year"]!.ToString();
            string folder = string.Concat(title.Where(ch => char.IsLetterOrDigit(ch) || ch == ' ')) + $" ({year})";
            string dir = Path.Combine(c.Root, show ? "Shows" : "Movies", folder);
            Directory.CreateDirectory(dir);
            new XElement(show ? "tvshow" : "movie", new XElement("title", title),
                new XElement("year", year), new XElement("plot", info["info"]?["description"]?.ToString()),
                new XElement("thumb", info["poster"]?.ToString()))
                .Save(Path.Combine(dir, show ? "tvshow.nfo" : "movie.nfo"));
            if (!show) await Save(list, Path.Combine(dir, folder), 0, 0);
            else
            {
                string season = Path.Combine(dir, "Season 01");
                Directory.CreateDirectory(season);
                foreach (var ep in list["seasons"]!.AsArray().First(s => s!["season"]!.ToString()=="1")!["episodes"]!.AsArray())
                    if (int.TryParse(ep!["episode"]!.ToString(), out int n))
                        await Save(ep, Path.Combine(season, $"S01E{n:00}"), 1, n);
            }
            progress.Report(show ? 100 : 50);

            async Task Save(JsonNode media, string file, int s, int e)
            {
                await File.WriteAllTextAsync(file+".strm", $"http://127.0.0.1:{c.Port}/Lift/{id}/{s}/{e}/play",ct);
                if (!c.Subtitles || media["cc"] is not JsonArray tracks) return;
                foreach (var track in tracks)
                {
                    string name = track!["name"]!.ToString();
                    string lang = name.StartsWith("Рус") ? "ru" : name.StartsWith("Укр") ? "uk" : "en";
                    string path = file+"."+lang+(name.Contains("форс") ? ".forced" : "")+".vtt";
                    if (File.Exists(path)) continue;
                    var url = new Uri(track["url"]!.ToString());
                    if(url.Scheme!="https" || !(url.Host.EndsWith(".infronix.ws") || url.Host.EndsWith(".llff.ws"))) continue;
                    string vtt = await Source.Http.GetStringAsync(url, ct);
                    if(vtt.StartsWith("WEBVTT")) await File.WriteAllTextAsync(path,vtt,ct);
                }
            }
        }
    }
}
