using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Authorization;
using Microsoft.Data.Sqlite;
using MediaBrowser.Controller.Library;
using MediaBrowser.Model.Tasks;
using System.Xml.Linq;

namespace Lift;

[ApiController,Authorize(Policy="RequiresElevation"),DownloadPermission(true),Route("Lift/Admin")]
public sealed class LiftAdminController:ControllerBase
{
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
        var traffic=Traffic.Current.Report(DateTimeOffset.Now);
        return Ok(new {traffic.Today,traffic.Day,ServerNow=DateTimeOffset.Now.ToString("yyyy-MM-ddTHH:mm:ss",System.Globalization.CultureInfo.InvariantCulture),Issues=issues,Counts=counts,Matched=matched,Queued=queued,Pending=pending,Errors=errors,
            Missing=missing,Numbering=numbering});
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
