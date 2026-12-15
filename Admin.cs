using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Authorization;
using Microsoft.Data.Sqlite;
using MediaBrowser.Controller.Library;
using MediaBrowser.Model.Tasks;
using System.Xml.Linq;

namespace Lift;

[ApiController,Authorize(Policy="RequiresElevation"),Route("Lift/Admin")]
public sealed class LiftAdminController:ControllerBase
{
    private static readonly object DiskLock=new();
    private static (string Root,DateTimeOffset At,Task<long> Work)? disk;
    private static long? Size(string root)
    {
        lock(DiskLock)
        {
            if(disk is not {} old||old.Root!=root||old.Work.IsCompleted&&old.At<DateTimeOffset.UtcNow.AddMinutes(-10))
                disk=(root,DateTimeOffset.UtcNow,Task.Run(()=>{
                    long sum=0;
                    foreach(var file in new DirectoryInfo(root).EnumerateFiles("*",new EnumerationOptions{
                        RecurseSubdirectories=true,IgnoreInaccessible=true,AttributesToSkip=FileAttributes.ReparsePoint}))
                        try{sum+=file.Length;}catch(IOException){}
                    return sum;
                }));
            var work=disk.Value.Work;
            return work.IsCompletedSuccessfully?work.Result:null;
        }
    }
    internal static Dictionary<int,string> Results(string root)
    {
        var latest=new Dictionary<int,string>();
        var report=Path.Combine(root,"tmdb-results.tsv");
        if(!System.IO.File.Exists(report))return latest;
        using var reader=new StreamReader(new FileStream(report,FileMode.Open,FileAccess.Read,FileShare.ReadWrite));
        while(reader.ReadLine() is string line)
        {
            var s=line.Split('\t');
            if(s.Length>=3&&int.TryParse(s[0],out int id))latest[id]=s[1];
        }
        return latest;
    }
    [HttpGet("Status")]
    public IActionResult Status()
    {
        var root=Path.Combine(Plugin.Current.Configuration.Root,"Pilot");
        var path=Path.Combine(root,"lift.sqlite");
        var counts=new int[7];
        long matched=0,queued=0,pending=0;
        var results=Results(root);
        int errors=0,missing=0,numbering=0;
        var issues=new List<object>();
        if(System.IO.File.Exists(path))
        {
            using var db=new SqliteConnection(new SqliteConnectionStringBuilder{DataSource=path,Mode=SqliteOpenMode.ReadOnly,Pooling=false}.ToString());
            db.Open();
            using var cmd=db.CreateCommand();
            cmd.CommandText="SELECT id,kind,tmdb IS NOT NULL,EXISTS(SELECT 1 FROM artwork a WHERE a.id=t.id),folder,tmdb FROM titles t";
            using(var rows=cmd.ExecuteReader())
            while(rows.Read())
            {
                int k=rows.GetInt32(1);
                if(k is >=1 and <=7)counts[k-1]++;
                matched+=rows.GetInt32(2);
                queued+=rows.GetInt32(3);
                var reason=results.GetValueOrDefault(rows.GetInt32(0));
                if(issues.Count<30&&reason is "numbering" or "error" or "conflict")
                {
                    string? detail=null;
                    if(reason=="numbering"&&!rows.IsDBNull(5)&&int.TryParse(rows.GetString(5),out int tmdb))
                    {
                        var file=Path.Combine(root,"numbering",tmdb+"-"+rows.GetInt32(0)+".txt");
                        if(System.IO.File.Exists(file))detail=string.Join(", ",System.IO.File.ReadLines(file).Take(3));
                    }
                    issues.Add(new {Title=rows.GetString(4),Reason=reason,Detail=detail});
                }
                switch(reason)
                {
                    case "unmatched":missing++;break;
                    case "numbering":numbering++;break;
                    case "error":case "conflict":errors++;break;
                }
            }
            cmd.CommandText="SELECT count(*) FROM pending";
            pending=(long)cmd.ExecuteScalar()!;
        }
        var previewFile=Path.Combine(root,"preview.json");
        PreviewImport.Estimate? preview=null;
        if(System.IO.File.Exists(previewFile))
        {
            try{preview=System.Text.Json.JsonSerializer.Deserialize<PreviewImport.Estimate>(System.IO.File.ReadAllText(previewFile));}
            catch(System.Text.Json.JsonException){}
        }
        return Ok(new {Preview=preview,ServerNow=DateTimeOffset.Now.ToString("yyyy-MM-ddTHH:mm:ss",System.Globalization.CultureInfo.InvariantCulture),Issues=issues,Counts=counts,Matched=matched,Queued=queued,Pending=pending,Errors=errors,
            Missing=missing,Numbering=numbering,Bytes=Directory.Exists(root)?Size(root):0});
    }
}

public sealed class RetryMetadata(ILibraryMonitor monitor):IScheduledTask
{
    public string Name=>"Lift · Повторить пропуски TMDB";
    public string Key=>"LiftRetry";
    public string Category=>"Lift";
    public string Description=>"Добавить в очередь TMDB ошибки, пропущенные карточки и несовпадения серий.";
    public IEnumerable<TaskTriggerInfo> GetDefaultTriggers()=>[];
    public async Task ExecuteAsync(IProgress<double> progress,CancellationToken ct)
    {
        await Sync.QueueRetry(monitor,ct);
        progress.Report(100);
    }
}

internal sealed partial class Sync
{
    internal static async Task QueueRetry(ILibraryMonitor monitor,CancellationToken ct)
    {
        using var guard=await Enter(ct);
        using var job=new Sync(Plugin.Current.Configuration,monitor);
        var results=LiftAdminController.Results(job.root);
        job.Commit(()=>{
            foreach(var (id,status) in results)
            {
                ct.ThrowIfCancellationRequested();
                if(status is "error" or "unmatched" or "numbering" or "conflict")
                    job.Exec("INSERT OR IGNORE INTO artwork SELECT id FROM titles WHERE id=$0",id);
            }
        });
    }
}

internal sealed partial class Sync
{
    internal static async Task AllMetadata(Enrich tm,ILibraryMonitor monitor,IProgress<double> progress,CancellationToken ct)
    {
        var config=Plugin.Current.Configuration;
        var paths=new List<(int Id,string File)>();
        using(var guard=await Enter(ct))
        using(var job=new Sync(config,monitor))
        using(var cmd=job.Command("SELECT id,kind,folder FROM titles ORDER BY id"))
        using(var reader=cmd.ExecuteReader())
        {
            while(reader.Read())
            {
                var k=reader.GetInt32(1);
                if(!job.enabled.Contains(k))continue;
                var cat=Pilot.Categories[k-1];
                paths.Add((reader.GetInt32(0),Path.Combine(job.root,cat.Folder,reader.GetString(2),cat.Series?"tvshow.nfo":"movie.nfo")));
            }
        }
        int done=0;
        foreach(var batch in paths.Chunk(Math.Clamp(config.Workers,1,4)))
        {
            using var guard=await Enter(ct);
            if(config.Root!=Plugin.Current.Configuration.Root)throw new InvalidOperationException("Lift root changed");
            using var job=new Sync(config,monitor);
            await tm.Process(batch.Select(x=>x.File).ToArray(),new Progress<double>(),ct);
            foreach(var (id,path) in batch)
            {
                if(!File.Exists(path))continue;
                job.Exec("UPDATE titles SET tmdb=$0 WHERE id=$1",External(XElement.Load(path),"tmdb"),id);
                job.Exec("DELETE FROM artwork WHERE id=$0",id);
                if(Path.GetFileName(path)=="tvshow.nfo")monitor.ReportFileSystemChanged(Path.GetDirectoryName(path)!);
            }
            done+=batch.Length;
            progress.Report(100.0*done/paths.Count);
        }
    }
}
