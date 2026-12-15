using MediaBrowser.Controller.Library;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Caching.Memory;
using System.Threading.Channels;
using System.Text.RegularExpressions;
using System.Xml.Linq;

namespace Lift;

internal sealed class CardRefresh(ILibraryManager library, ILibraryMonitor monitor, ILogger<CardRefresh> log, Enrich tm):BackgroundService
{
    private static readonly Channel<Guid> Cards=Channel.CreateBounded<Guid>(128);
    internal static void Request(Guid id)=>Cards.Writer.TryWrite(id);
    protected override async Task ExecuteAsync(CancellationToken ct)
    {
        using var recent=new MemoryCache(new MemoryCacheOptions{SizeLimit=1024});

        while(!ct.IsCancellationRequested)
        {
            try
            {
                if(Cards.Reader.TryRead(out var guid))
                {
                    var cfg=Plugin.Current.Configuration;
                    var path=library.GetItemById(guid)?.Path;
                    if(path==null)continue;
                    var parts=Path.GetRelativePath(Path.Combine(cfg.Root,"Pilot"),path).Split(Path.DirectorySeparatorChar);
                    if(parts.Length<2||!Pilot.Categories.Any(c=>c.Folder==parts[0]))continue;
                    var match=Regex.Match(parts[1],@"\[Lift-(\d+)\]$");
                    if(!match.Success||!int.TryParse(match.Groups[1].Value,out int id)||recent.TryGetValue(id,out _))continue;
                    recent.Set(id,true,new MemoryCacheEntryOptions().SetSize(1).SetAbsoluteExpiration(TimeSpan.FromSeconds(30)));
                    if(await Sync.Card(id,parts[1],cfg,monitor,ct))
                    {
                        recent.Set(id,true,new MemoryCacheEntryOptions().SetSize(1).SetAbsoluteExpiration(TimeSpan.FromMinutes(10)));
                        log.LogInformation("Lift checked card {LiftId}",id);
                    }
                    continue;
                }
                await Task.Delay(60,ct);
                if(Plugin.Current.Configuration.AutoTmdb && await Sync.Artwork(tm,monitor,ct))continue;
                using var timeout=CancellationTokenSource.CreateLinkedTokenSource(ct);
                timeout.CancelAfter(TimeSpan.FromSeconds(10));
                try{await Cards.Reader.WaitToReadAsync(timeout.Token);}catch(OperationCanceledException)when(!ct.IsCancellationRequested){}
            }
            catch(Exception e)when(!ct.IsCancellationRequested)
            {
                log.LogWarning("Lift background update: {Reason}",e.GetType().Name);
                await Task.Delay(1500,ct);
            }
        }
    }
}

internal sealed partial class Sync
{
    internal static async Task<bool> Card(int id,string folder,Settings cfg,ILibraryMonitor monitor,CancellationToken ct)
    {
        using var guard=await Enter(ct);
        if(!File.Exists(Path.Combine(cfg.Root,"Pilot","lift.sqlite")))return false;
        using var job=new Sync(cfg,monitor);
        if(!int.TryParse(job.Get("SELECT kind FROM titles WHERE id=$0 AND folder=$1",id,folder),out int kind)||!job.enabled.Contains(kind))return false;
        var data=await Pilot.Read("info/"+id,null,ct);
        if(data["id"]?.GetValue<int>()!=id||data["type"]?.GetValue<int>()!=kind)return false;
        job.SaveTitle(data,id,kind,ct);
        job.Flush();
        return true;
    }

    internal static async Task<bool> Artwork(Enrich tm,ILibraryMonitor monitor,CancellationToken ct)
    {
        var cfg=Plugin.Current.Configuration;
        if(!File.Exists(Path.Combine(cfg.Root,"Pilot","lift.sqlite")))return false;
        using var guard=await Enter(ct);
        using var job=new Sync(cfg,monitor);
        if(job.Get("SELECT value FROM state WHERE key='metadata6'")==null)
        {
            job.Commit(()=>{
                job.Exec("INSERT OR IGNORE INTO artwork SELECT id FROM titles WHERE tmdb IS NOT NULL");
                job.Exec("INSERT INTO state VALUES('metadata6','queued')");
            });
        }
        if(job.Get("SELECT value FROM state WHERE key='absolute7'")==null)
        {
            var report=Path.Combine(job.root,"tmdb-results.tsv");
            var latest=new Dictionary<int,string>();
            if(File.Exists(report))
                foreach(var line in File.ReadLines(report))
                {
                    var parts=line.Split('\t');
                    if(parts.Length>=3&&int.TryParse(parts[0],out var id))latest[id]=parts[1];
                }
            job.Commit(()=>{
                foreach(var (id,status) in latest)
                    if(status is "numbering" or "error")job.Exec("INSERT OR IGNORE INTO artwork SELECT id FROM titles WHERE id=$0",id);
                job.Exec("INSERT INTO state VALUES('absolute7','queued')");
            });
        }
        var paths=new Dictionary<int,string>();
        using(var cmd=job.Command("SELECT id,kind,folder FROM artwork JOIN titles USING(id) ORDER BY id DESC"))
        using(var reader=cmd.ExecuteReader())
        {
            while(paths.Count<Math.Clamp(cfg.Workers,1,4)&&reader.Read())
            {
                int kind=reader.GetInt32(1);
                if(!job.enabled.Contains(kind))continue;
                var cat=Pilot.Categories[kind-1];
                paths.Add(reader.GetInt32(0),Path.Combine(job.root,cat.Folder,reader.GetString(2),cat.Series?"tvshow.nfo":"movie.nfo"));
            }
        }
        if(paths.Count==0)return false;
        await tm.Process(paths.Values.ToArray(),new Progress<double>(),ct,true);
        foreach(var (id,path) in paths)
        {
            if(File.Exists(path))
            {
                job.Exec("UPDATE titles SET tmdb=$0 WHERE id=$1",External(XElement.Load(path),"tmdb"),id);
                if(Path.GetFileName(path)=="tvshow.nfo")monitor.ReportFileSystemChanged(Path.GetDirectoryName(path)!);
            }
            job.Exec("DELETE FROM artwork WHERE id=$0",id);
        }
        return true;
    }
}
