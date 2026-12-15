using MediaBrowser.Controller.Library;
using MediaBrowser.Model.Tasks;
using System.Text.Json;

namespace Lift;

public sealed class FullImport(ILibraryMonitor monitor):IScheduledTask
{
    public string Name=>"Lift · Полный импорт";
    public string Key=>"LiftFull";
    public string Category=>"Lift";
    public string Description=>"Все страницы выбранных категорий. Требует включения полного импорта в настройках Lift.";
    public IEnumerable<TaskTriggerInfo> GetDefaultTriggers()=>[];
    public Task ExecuteAsync(IProgress<double> progress,CancellationToken ct)=>Sync.Full(progress,ct,monitor);
}

internal sealed partial class Sync
{
    private static readonly int[] EstimatedPages=PreviewImport.Reference.Select(n=>(n+99)/100).ToArray();
    internal static async Task Full(IProgress<double> progress,CancellationToken ct,ILibraryMonitor monitor)
    {
        var cfg=Plugin.Current.Configuration;
        if(!cfg.AllowFull)throw new InvalidOperationException("Включите полный импорт в настройках Lift.");
        int[] categories;
        using(await Enter(ct))
        using(var job=new Sync(cfg,monitor))
        {
            categories=job.enabled.Order().ToArray();
            if(categories.Length==0)throw new InvalidOperationException("Выберите категории Lift.");
            job.Exec("CREATE TABLE IF NOT EXISTS full_seen(id INTEGER PRIMARY KEY, kind INTEGER NOT NULL)");
            var scope=string.Join(",",categories);
            if(job.Get("SELECT value FROM state WHERE key='full_scope'") is string saved && saved!=scope)
                throw new InvalidOperationException("Восстановите выбранные категории для продолжения импорта: "+saved);
            job.Commit(()=>{
                job.Exec("INSERT OR REPLACE INTO state VALUES('full_scope',$0)",scope);
                job.Exec("INSERT OR REPLACE INTO state VALUES('full','running')");
            });
        }
        int failures=0;
        int total=categories.Sum(k=>EstimatedPages[k-1]),done=0;
        foreach(var kind in categories)
        {
            var cat=Pilot.Categories[kind-1];
            string key="page-"+kind;
            while(true)
            {
                ct.ThrowIfCancellationRequested();
                if(!Plugin.Current.Configuration.AllowFull||Plugin.Current.Configuration.Root!=cfg.Root)
                    throw new InvalidOperationException("Настройки импорта изменились.");
                using var guard=await Enter(ct);
                using var job=new Sync(cfg,monitor);
                int page=int.Parse(job.Get("SELECT value FROM state WHERE key=$0",key)??"1");
                if(page==0)break;
                if(page==1||page%10==0)
                    if(PreviewImport.Available(job.root) is long free&&free<512L*1024*1024)
                        throw new IOException("Для продолжения импорта освободите место. Осталось менее 512 МиБ.");
                if(page>3000)throw new InvalidDataException("Page limit");
                if(page==1 && job.Get("SELECT snapshot FROM heads WHERE kind=$0",kind)==null)
                    await job.Discover(kind,false,ct);
                if(job.Get("SELECT value FROM state WHERE key='port'")==null)
                    job.Exec("INSERT OR IGNORE INTO state VALUES('port',$0)",cfg.Port);
                string stage="stage-"+kind;
                int[] ids;
                if(job.Get("SELECT value FROM state WHERE key=$0",stage) is string staged)
                    ids=JsonSerializer.Deserialize<int[]>(staged)!;
                else
                {
                    var rows=(await Pilot.Read($"list/categories?category={cat.Api}&page={page}&limit=100&sort=updated",null,ct)).AsArray();
                    if(page==1&&rows.Count==0||rows.Count>100)throw new InvalidDataException(cat.Api);
                    if(rows.Count<100 && (await Pilot.Read($"list/categories?category={cat.Api}&page={page+1}&limit=100&sort=updated",null,ct)).AsArray().Count>0)
                        throw new InvalidDataException("Пустая или неполная страница внутри категории "+cat.Api);
                    ids=rows.Select(x=>x?["type"]?.GetValue<int>()==kind && x["id"]?.GetValue<int>()>0
                        ?x["id"]!.GetValue<int>():throw new InvalidDataException(cat.Api)).ToArray();
                    job.Commit(()=>{
                        var before=job.Get("SELECT count(*) FROM full_seen");
                        foreach(var id in ids)
                        {
                            job.Exec("INSERT OR IGNORE INTO full_seen VALUES($0,$1)",id,kind);
                            if(job.Get("SELECT digest FROM titles WHERE id=$0",id)==null)job.Queue(id,kind);
                        }
                        if(ids.Length==100&&before==job.Get("SELECT count(*) FROM full_seen"))
                            throw new InvalidDataException("Повтор страницы "+cat.Api);
                        job.Exec("INSERT OR REPLACE INTO state VALUES($0,$1)",stage,JsonSerializer.Serialize(ids));
                    });
                }
                await job.Drain(new Progress<double>(),ct,ids.ToHashSet());
                job.Flush();
                if(job.errors.Count>0)
                {
                    failures+=job.errors.Count;
                    File.AppendAllLines(Path.Combine(job.root,"full-errors.txt"),job.errors);
                }
                job.Commit(()=>{
                    job.Exec("INSERT OR REPLACE INTO state VALUES($0,$1)",key,ids.Length<100?0:page+1);
                    job.Exec("DELETE FROM state WHERE key=$0",stage);
                });
                progress.Report(Math.Min(99,100.0*(done+Math.Min(page,EstimatedPages[kind-1]))/total));
                File.WriteAllText(Path.Combine(job.root,"full.json"),JsonSerializer.Serialize(new {
                    category=cat.Api,page,failures,uniqueIds=job.Get("SELECT count(*) FROM full_seen"),titles=job.Get("SELECT count(*) FROM titles"),
                    tmdbPending=job.Get("SELECT count(*) FROM artwork"),updated=DateTimeOffset.UtcNow}));
                if(ids.Length<100)break;
            }
            done+=EstimatedPages[kind-1];
        }
        using(await Enter(ct))
        using(var job=new Sync(cfg,monitor))
        {
            var retry=new HashSet<int>();
            using(var cmd=job.Command("SELECT id FROM full_seen JOIN pending USING(id)"))
            using(var r=cmd.ExecuteReader())while(r.Read())retry.Add(r.GetInt32(0));
            if(retry.Count>0)await job.Drain(new Progress<double>(),ct,retry);
            job.Flush();
            failures=int.Parse(job.Get("SELECT count(*) FROM full_seen s LEFT JOIN titles t ON t.id=s.id WHERE t.digest IS NULL")!);
            var count=job.Get("SELECT count(*) FROM full_seen");
            var summary=new {completed=DateTimeOffset.UtcNow,uniqueIds=count,failures,retried=retry.Count,titles=job.Get("SELECT count(*) FROM titles")};
            File.WriteAllText(Path.Combine(job.root,"full.json"),JsonSerializer.Serialize(summary));
            job.Commit(()=>{
                job.Exec("DELETE FROM state WHERE key IN ('full','full_scope') OR key LIKE 'page-%' OR key LIKE 'stage-%'");
                job.Exec("DELETE FROM full_seen");
            });
            if(failures>0)throw new InvalidDataException($"Lift: {failures} карточек в очереди повторной проверки. См. full-errors.txt");
            progress.Report(100);
        }
    }
}
