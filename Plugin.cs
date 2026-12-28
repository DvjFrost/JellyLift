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
    public string DownloadMode {get;set;}="standard";
    public string Codec { get; set; } = "h264";
    public int Height { get; set; } = 720;
    public DeviceLimit[] DeviceLimits {get;set;}=[];
    public string VoicePriorities {get;set;}="";
    public bool RememberVoice {get;set;}=true;
    public string[] DownloadTargets {get;set;}=[];
    public int Port { get; set; } = 8096;
    public string Root { get; set; } = "";
    public int Workers { get; set; } = 1;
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
        [new() { Name = "Lift", EmbeddedResourcePath = "Lift.settings.html" },
         new(){Name="LiftDownloads",DisplayName="Загрузки Lift",EnableInMainMenu=true,MenuIcon="download",EmbeddedResourcePath="Lift.downloads.html"}];
}

internal static class Source
{
    internal static readonly HttpClient Http = new(new TrafficHandler(new HttpClientHandler {
        AutomaticDecompression = DecompressionMethods.All, AllowAutoRedirect = false
    },Traffic.Current)) { Timeout = TimeSpan.FromSeconds(25) };

    internal static Task<JsonNode> Get(string path,CancellationToken ct)=>LiftRequests.Read(path,null,ct,true);
}
