using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using MediaBrowser.Controller.Library;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Caching.Memory;

namespace Lift;

internal record LocalTitle(int Id,string Name,bool Series,string Directory);
internal static class DownloadCatalog
{
    private static readonly MemoryCache Cache=new(new MemoryCacheOptions{SizeLimit=12});
    internal static List<LocalTitle> Find(string? text,int id=0)
    {
        var root=Path.Combine(Plugin.Current.Configuration.Root,"Pilot");
        var dbPath=Path.Combine(root,"lift.sqlite");
        var result=new List<LocalTitle>();
        if(!File.Exists(dbPath))return result;
        using var db=new SqliteConnection(new SqliteConnectionStringBuilder{DataSource=dbPath,Mode=SqliteOpenMode.ReadOnly}.ToString());
        db.Open();
        using var cmd=db.CreateCommand();
        cmd.CommandText="SELECT id,kind,folder FROM titles"+(id>0?" WHERE id=$id":"");
        if(id>0)cmd.Parameters.AddWithValue("$id",id);
        using var rows=cmd.ExecuteReader();
        while(rows.Read()&&result.Count<40)
        {
            var folder=rows.GetString(2);
            if(text!=null&&!folder.Contains(text,StringComparison.OrdinalIgnoreCase))continue;
            if(Path.GetFileName(folder)!=folder||folder is "." or "..")continue;
            var cat=Pilot.Categories[rows.GetInt32(1)-1];
            result.Add(new(rows.GetInt32(0),folder,cat.Series,Path.Combine(root,cat.Folder,folder)));
        }
        return result;
    }
    internal static string[] Episodes(LocalTitle t)=>t.Series?
        System.IO.Directory.GetFiles(t.Directory,"*.strm",new EnumerationOptions{
            RecurseSubdirectories=true,MaxRecursionDepth=1,AttributesToSkip=FileAttributes.ReparsePoint})
            .Select(f=>Path.GetFileNameWithoutExtension(f)).Where(n=>Regex.IsMatch(n,@"^S\d+E\d+(-E\d+)?$"))
            .Order().ToArray():[];
    internal static string EpisodePath(LocalTitle title,string stem)
    {
        int season=int.Parse(stem[1..stem.IndexOf('E')]);
        return Path.Combine(title.Directory,$"Season {season:00}",stem+".strm");
    }
    internal static string Stem(int season,string label)
    {
        if(season<0||season>9999||!Regex.IsMatch(label??"",@"^[0-9]{1,6}(-[0-9]{1,6})?$"))throw new InvalidDataException();
        return $"S{season:00}"+string.Join("-",label!.Split('-').Select(n=>"E"+int.Parse(n).ToString("00")));
    }
    internal static async Task<LiftStreams> Streams(LocalTitle title,int season,string label,string codec,CancellationToken ct)
    {
        var stem=Stem(season,label);
        if(!title.Series && (season!=0||label!="0"))throw new InvalidDataException();
        var path=title.Series?Path.Combine(title.Directory,$"Season {season:00}",stem+".strm"):Path.Combine(title.Directory,"movie.strm");
        if(!File.Exists(path))throw new InvalidDataException();
        var key=codec switch{"h264"=>"hls","vp9"=>"dash_vp9","av1"=>"dash_av1",_=>throw new InvalidDataException()};
        var media=await LiftRequests.Read($"playlist?id={title.Id}",null,ct);
        if(title.Series)media=media["seasons"]?.AsArray().FirstOrDefault(s=>s?["season"]?.ToString()==season.ToString())?
            ["episodes"]?.AsArray().FirstOrDefault(e=>e?["episode_label"]?.ToString()==label||e?["episode"]?.ToString()==label)
            ??throw new InvalidDataException();
        if(media["streams"]?[key] is not JsonNode stream)return new([],[]);
        var url=LiftStreams.Cdn(new Uri("https://invalid.invalid/"),stream.ToString());
        var text=await Cache.GetOrCreateAsync(url,async entry=>{
            entry.SetSize(1).SetAbsoluteExpiration(TimeSpan.FromSeconds(60));
            return await Source.Http.GetStringAsync(url,ct);
        });
        return LiftStreams.Parse(text!,url,codec,media["audio"]?["names"] as JsonArray);
    }
}

[ApiController,Authorize,DownloadPermission,Route("Lift/Downloads")]
public sealed class DownloadsController(ILibraryManager library,DownloadQueue queue):ControllerBase
{
    private DownloadAccess Access=>DownloadAccess.Current(HttpContext);
    private IReadOnlyList<DownloadDestination> Targets() =>
        DownloadLibraries.List(library.GetVirtualFolders(),Plugin.Current.Configuration.Root);
    private bool Visible(LocalTitle title) => Access.Visible(title.Series ? title.Directory :
        Path.Combine(title.Directory,"movie.strm"));
    private string[] EpisodesFor(LocalTitle title) => DownloadCatalog.Episodes(title)
        .Where(stem=>Access.Visible(DownloadCatalog.EpisodePath(title,stem))).ToArray();

    [HttpGet("Libraries")]
    public IActionResult Libraries()=>Ok(Access.Choices(Targets()));
    [HttpGet("Search")]
    public IActionResult Search(string q)=>q.Trim().Length is <2 or >150?BadRequest():
        Ok(DownloadCatalog.Find(q.Trim()).Where(Visible).Select(t=>new{t.Id,t.Name,t.Series}));
    [HttpGet("Episodes")]
    public IActionResult Episodes(int id)=>id>0 && DownloadCatalog.Find(null,id).SingleOrDefault() is {} title && Visible(title)?
        Ok(EpisodesFor(title)):NotFound();
    [HttpGet("Options")]
    public async Task<IActionResult> Options(int id,int season,string episode,string codec,CancellationToken ct)
    {
        if(id<=0||DownloadCatalog.Find(null,id).SingleOrDefault() is not {} t || !Visible(t))return NotFound();
        try
        {
            if(t.Series && !Access.Visible(DownloadCatalog.EpisodePath(t,DownloadCatalog.Stem(season,episode))))
                return NotFound();
            var variants=await DownloadCatalog.Streams(t,season,episode,codec,ct);
            return Ok(new{Heights=variants.Video.Select(v=>v.Height).Distinct().OrderDescending(),
                Audio=variants.Audio.Select(a=>a.Name)});
        }
        catch(Exception)when(!ct.IsCancellationRequested){return StatusCode(502,"Поток временно недоступен");}
    }
    [HttpGet]
    public IActionResult Jobs()=>Ok(queue.Status(Access));
    [HttpPost]
    public IActionResult Add(DownloadRequest request)
    {
        if(request.Id<1||request.Height<1||request.Audio<0||request.Codec is not ("h264" or "vp9" or "av1")||
           request.Voice.Length>300||request.Episode.Length>15||request.Destination.Length!=64||
           DownloadCatalog.Find(null,request.Id).SingleOrDefault() is not {} title||
           !Visible(title) || Targets().FirstOrDefault(x=>x.Id==request.Destination && x.Series==title.Series)
               is not {} dest || !Access.Target(dest))
            return BadRequest();
        try
        {
            var selection=title.Series?DownloadSelection.Expand(request,EpisodesFor(title)):
                request.Season==0&&request.Episode=="0"?[request]:Array.Empty<DownloadRequest>();
            if(selection.Length==0)return BadRequest();
            var count=queue.Add(selection,title.Name,dest.Path,title.Series,Access);
            return count>0?Accepted(new{Added=count,Skipped=selection.Length-count}):Conflict();
        }
        catch(InvalidDataException){return BadRequest();}
    }
    [HttpDelete("history")]
    public IActionResult Clear()=>Ok(new{Removed=queue.ClearHistory(Access)});
    [HttpDelete("history/{id:guid}")]
    public IActionResult Remove(Guid id)=>queue.RemoveHistory(id,Access)?Ok():Conflict();
    [HttpDelete("batch/{id:guid}")]
    public IActionResult CancelBatch(Guid id)=>queue.CancelBatch(id,Access)?Ok():NotFound();
    [HttpDelete("{id:guid}")]
    public IActionResult Cancel(Guid id)=>queue.Cancel(id,Access)?Ok():NotFound();
}
