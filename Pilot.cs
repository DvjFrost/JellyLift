using MediaBrowser.Model.Tasks;
using System.Diagnostics;
using System.Net.Http.Json;
using System.Text.Json.Nodes;
using System.Xml.Linq;
using System.Text.RegularExpressions;

namespace Lift;

internal static class Pilot
{
    internal record CategoryDef(string Folder, string Api, int Count, bool Series);
    internal static readonly CategoryDef[] Categories = [
        new("Movies","films",745,false), new("Cartoons","cartoons",30,false),
        new("Series","series",180,true), new("TVShows","tvshows",9,true),
        new("CartoonSeries","cartoon_series",17,true), new("AnimeMovies","anime_films",5,false),
        new("AnimeSeries","anime_series",14,true)
    ];

    internal static Task<JsonNode> Read(string endpoint,string[]? ids,CancellationToken ct)=>LiftRequests.Read(endpoint,ids,ct);
}
