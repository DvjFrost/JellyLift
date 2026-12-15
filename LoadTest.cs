using MediaBrowser.Controller.Library;
using MediaBrowser.Model.Tasks;
using System.Text.Json;

namespace Lift;

public sealed class LoadTest(ILibraryMonitor monitor):IScheduledTask
{
    public string Name=>"Lift · Расширить выборку до 10 000";
    public string Key=>"LiftLoadTest";
    public string Category=>"Lift";
    public string Description=>"Довести семь категорий до десятикратных пробных квот. Для продолжения запустите повторно.";
    public IEnumerable<TaskTriggerInfo> GetDefaultTriggers()=>[];
    public Task ExecuteAsync(IProgress<double> progress,CancellationToken ct)=>Sync.Expand(progress,ct,monitor);
}

internal sealed partial class Sync
{
    private sealed class Lease(IDisposable initial):IDisposable
    {
        IDisposable? current=initial;
        public void Dispose(){current?.Dispose();current=null;}
        public async Task Yield(CancellationToken ct){Dispose();current=await Enter(ct);}
    }
    internal static async Task Expand(IProgress<double> progress,CancellationToken ct,ILibraryMonitor monitor)
    {
        var cfg=Plugin.Current.Configuration;
        var started=DateTimeOffset.UtcNow;
        int pages=0,batches=0,writes=0;
        using var guard=new Lease(await Enter(ct));
        using var job=new Sync(cfg,monitor);
        int Count(int kind)=>int.Parse(job.Get("SELECT count(*) FROM titles WHERE kind=$0",kind)!);
        int Total()=>int.Parse(job.Get("SELECT count(*) FROM titles")!);
        if(job.Get("SELECT value FROM state WHERE key='full'")!=null)throw new InvalidOperationException("Full import in progress");
        foreach(int k in job.enabled)
            if(job.Get("SELECT snapshot FROM heads WHERE kind=$0",k)==null)await job.Discover(k,false,ct);
        if(job.Pending().Count!=0)await job.Drain(new Progress<double>(),ct);
        job.Flush();
        foreach(int kind in job.enabled.Order())
        {
            var cat=Pilot.Categories[kind-1];
            for(int page=1;page<=200;page++)
            {
                await guard.Yield(ct);
                ct.ThrowIfCancellationRequested();
                int left=Math.Min(10000-Total(),10*cat.Count-Count(kind));
                if(left<=0)break;
                var list=(await Pilot.Read($"list/categories?category={cat.Api}&page={page}&limit=100&sort=updated",null,ct)).AsArray();
                pages++;
                var ids=list.Select(x=>x?["type"]?.GetValue<int>()==kind&&x["id"]?.GetValue<int>()>0
                    ?x["id"]!.GetValue<int>():throw new InvalidDataException(cat.Api))
                    .Distinct().Where(id=>job.Get("SELECT 1 FROM titles WHERE id=$0 UNION SELECT 1 FROM pending WHERE id=$0",id)==null)
                    .Take(left).ToHashSet();
                job.Commit(()=>{foreach(var id in ids)job.Queue(id,kind);});
                await job.Drain(new Progress<double>(),ct,ids);
                job.Flush();
                batches=job.batches;writes=job.writes;
                int titles=Total();
                progress.Report(titles/100.0);
                File.WriteAllText(Path.Combine(job.root,"load-test.json"),JsonSerializer.Serialize(new {
                    started,updated=DateTimeOffset.UtcNow,cat.Api,page,pages,batches,writes,titles,job.errors,
                    tmdbPending=job.Get("SELECT count(*) FROM artwork")}));
                if(job.errors.Count>0)throw new InvalidDataException(string.Join(", ",job.errors.Take(5)));
                if(list.Count<100)break;
            }
        }
        job.Exec("INSERT OR IGNORE INTO state VALUES('port',$0)",cfg.Port);
        progress.Report(100);
    }
}
