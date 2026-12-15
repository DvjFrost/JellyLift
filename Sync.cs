using MediaBrowser.Controller.Library;
using MediaBrowser.Model.Tasks;
using Microsoft.Data.Sqlite;
using System.Text.Json.Nodes;
using System.Text.Json;
using System.Xml.Linq;
using System.Text.RegularExpressions;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Lift;

internal sealed class ResumeLift(ITaskManager scheduler,ILogger<ResumeLift> log): BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken ct)
    {
        try
        {
            await Task.Delay(TimeSpan.FromSeconds(12),ct);
            var settings=Plugin.Current.Configuration;
            var file=Path.Combine(settings.Root,"Pilot","lift.sqlite");
            if(!File.Exists(file))return;
            using var db=new SqliteConnection(new SqliteConnectionStringBuilder{
                DataSource=file,Mode=SqliteOpenMode.ReadOnly,Pooling=false}.ToString());
            db.Open();
            using var cmd=db.CreateCommand();
            cmd.CommandText="SELECT value FROM state WHERE key='full'";
            bool full=settings.AllowFull && cmd.ExecuteScalar()?.ToString()=="running";
            if(full)scheduler.QueueScheduledTask<FullImport>();
            cmd.CommandText="SELECT value FROM state WHERE key='incomplete'";
            var mode=cmd.ExecuteScalar()?.ToString();
            if(mode=="pilot")scheduler.QueueScheduledTask<Pilot>();
            else if(mode=="daily")scheduler.QueueScheduledTask<Daily>();
            else if(mode==null&&!full)
            {
                cmd.CommandText="SELECT EXISTS(SELECT 1 FROM pending) OR EXISTS(SELECT 1 FROM notify)";
                if(Convert.ToInt32(cmd.ExecuteScalar())!=0)scheduler.QueueScheduledTask<Daily>();
            }
        }
        catch(OperationCanceledException) when(ct.IsCancellationRequested){}
        catch(Exception ex){log.LogWarning("Lift resume failed: {Reason}",ex.GetType().Name);}
    }
}

public sealed class Daily(ILibraryMonitor monitor) : IScheduledTask
{
    public string Name=>"Lift · Ежедневные изменения";
    public string Key=>"LiftDaily";
    public string Description=>"Проверить ленту обновлений и продолжить незавершённую очередь Lift.";
    public string Category=>"Lift";
    public IEnumerable<TaskTriggerInfo> GetDefaultTriggers() =>
        [new(){Type=TaskTriggerInfoType.DailyTrigger,TimeOfDayTicks=TimeSpan.FromHours(4).Ticks}];
    public Task ExecuteAsync(IProgress<double> progress,CancellationToken ct)=>Sync.Run(false,progress,ct,monitor);
}

internal sealed partial class Sync : IDisposable
{
    private static readonly SemaphoreSlim Gate=new(1);
    private sealed class Guard:IDisposable{public void Dispose()=>Gate.Release();}
    internal static async Task<IDisposable> Enter(CancellationToken ct)
    {
        await Gate.WaitAsync(ct);
        return new Guard();
    }
    private readonly SqliteConnection db;
    private readonly string root;
    private readonly Settings config;
    private readonly ILibraryMonitor monitor;
    private readonly HashSet<int> enabled;
    private int pages,batches,writes,changed,skipped;
    private readonly List<string> errors=[];
    internal record Feed(int Id,string Hash);
    private static string Hash(string text)=>Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text)));

    private Sync(Settings settings,ILibraryMonitor library)
    {
        config=settings;
        root=Path.GetFullPath(Path.Combine(config.Root,"Pilot"));
        monitor=library;
        Directory.CreateDirectory(root);
        enabled=Enumerable.Range(1,7).Where(i=>settings.EnabledCategories.Split(',').Contains(Pilot.Categories[i-1].Api)).ToHashSet();
        db=new(new SqliteConnectionStringBuilder{DataSource=Path.Combine(root,"lift.sqlite"),Pooling=false}.ToString());
        db.Open();
        Exec("""
            CREATE TABLE IF NOT EXISTS titles(id INTEGER PRIMARY KEY, kind INTEGER NOT NULL, folder TEXT NOT NULL,
              tmdb TEXT, digest TEXT, metadata TEXT, episodes TEXT, updated TEXT);
            CREATE TABLE IF NOT EXISTS pending(id INTEGER PRIMARY KEY,kind INTEGER NOT NULL);
            CREATE TABLE IF NOT EXISTS heads(kind INTEGER PRIMARY KEY, snapshot TEXT NOT NULL);
            CREATE TABLE IF NOT EXISTS notify(folder TEXT PRIMARY KEY);
            CREATE TABLE IF NOT EXISTS artwork(id INTEGER PRIMARY KEY);
            CREATE TABLE IF NOT EXISTS state(key TEXT PRIMARY KEY,value TEXT);
            """);
    }
    public void Dispose()=>db.Dispose();
    private SqliteCommand Command(string sql,params object?[] args)
    {
        var cmd=db.CreateCommand();
        cmd.CommandText=sql;
        for(int i=0;i<args.Length;i++)cmd.Parameters.AddWithValue("$"+i,args[i]??DBNull.Value);
        return cmd;
    }
    private void Exec(string sql,params object?[] args)
    {
        using var cmd=Command(sql,args);
        cmd.ExecuteNonQuery();
    }
    private string? Get(string sql,params object?[] args)
    {
        using var cmd=Command(sql,args);
        var value=cmd.ExecuteScalar();
        return value is null or DBNull ? null : value.ToString();
    }
    private void Commit(Action apply)
    {
        Exec("BEGIN IMMEDIATE");
        try{apply();Exec("COMMIT");}
        catch{Exec("ROLLBACK");throw;}
    }
    private void Queue(int id,int kind)=>Exec("INSERT OR IGNORE INTO pending VALUES($0,$1)",id,kind);
    private void Bootstrap(int kind)
    {
        var c=Pilot.Categories[kind-1];
        var dir=Path.Combine(root,c.Folder);
        Directory.CreateDirectory(dir);
        Commit(()=>{
            foreach(var folder in Directory.EnumerateDirectories(dir))
            {
                var match=Regex.Match(Path.GetFileName(folder),@"\[Lift-(\d+)\]$");
                if(!match.Success)continue;
                var id=int.Parse(match.Groups[1].Value);
                var file=Path.Combine(folder,c.Series?"tvshow.nfo":"movie.nfo");
                if(!File.Exists(file))continue;
                var doc=XElement.Load(file);
                if(External(doc,"lift")!=id.ToString())continue;
                Exec("INSERT OR IGNORE INTO titles(id,kind,folder,tmdb) VALUES($0,$1,$2,$3)",id,kind,Path.GetFileName(folder),External(doc,"tmdb"));
                Queue(id,kind);
            }
        });
    }
    private static string? External(XElement doc,string type)=>doc.Elements("uniqueid").FirstOrDefault(e=>(string?)e.Attribute("type")==type)?.Value;
    internal static int Anchor(List<Feed> fresh,Feed[] prior)
    {
        int n=Math.Min(30,prior.Length);
        if(n==0)return -1;
        for(int i=0;i+n<=fresh.Count;i++)
        {
            int k=Array.IndexOf(prior,fresh[i]);
            if(k>=0 && k+n<=prior.Length && fresh.Skip(i).Take(n).SequenceEqual(prior.Skip(k).Take(n)))return i;
        }
        return -1;
    }
    private async Task Discover(int kind,bool pilot,CancellationToken ct)
    {
        var c=Pilot.Categories[kind-1];
        var previous=Get("SELECT snapshot FROM heads WHERE kind=$0",kind);
        if(previous==null)Bootstrap(kind);
        var prior=JsonSerializer.Deserialize<Feed[]>(previous??"[]")!;
        var fresh=new List<Feed>();
        var seen=new HashSet<int>();
        int boundary=-1;
        for(int page=1;page<=40;page++)
        {
            ct.ThrowIfCancellationRequested();
            var rows=(await Pilot.Read($"list/categories?category={c.Api}&page={page}&limit=100&sort=updated",null,ct)).AsArray();
            pages++;
            if(page==1 && rows.Count==0)throw new InvalidDataException(c.Api+" returned an empty list");
            foreach(var row in rows)
            {
                var id=row!["id"]!.GetValue<int>();
                if(id<=0 || row["type"]!.GetValue<int>()!=kind)throw new InvalidDataException(c.Api);
                if(!seen.Add(id))continue;
                // Exclude changing play counters and signed streaming URLs.
                var fields=new[]{"name","origin_name","year","quality","serial_status","poster","kp_rating","imdb_rating"};
                fresh.Add(new Feed(id,Hash(JsonSerializer.Serialize(fields.Select(f=>row[f]?.ToString())))));
            }
            boundary=Anchor(fresh,prior);
            if(rows.Count<100 || ((prior.Length==0||boundary>=0)&&(!pilot||fresh.Count>=c.Count)))break;
            if(page==40)throw new InvalidDataException(c.Api+": no overlap within 40 pages, previous snapshot retained");
        }
        // Commit the work list and the feed checkpoint together. Pending rows survive cancellation.
        Commit(()=>{
            var known=prior.ToDictionary(r=>r.Id);
            int prefix=boundary<0?fresh.Count:boundary;
            int lastKnown=fresh.FindLastIndex(row=>known.ContainsKey(row.Id));
            for(int i=0;i<fresh.Count;i++)
            {
                var entry=fresh[i];
                bool seed=pilot && i<c.Count;
                if(!seed && (prior.Length==0||i>=prefix &&
                    (known.TryGetValue(entry.Id,out var old)?old.Hash==entry.Hash:i>lastKnown)))continue;
                if(seed||config.IncludeNewTitles||Get("SELECT folder FROM titles WHERE id=$0",entry.Id)!=null)
                    Queue(entry.Id,kind);
                else skipped++;
            }
            Exec("INSERT OR REPLACE INTO heads VALUES($0,$1)",kind,JsonSerializer.Serialize(fresh.Take(100)));
        });
    }
    private List<(int Id,int Kind)> Pending()
    {
        using var cmd=Command("SELECT id,kind FROM pending ORDER BY id");
        using var r=cmd.ExecuteReader();
        var result=new List<(int,int)>();
        while(r.Read())if(enabled.Contains(r.GetInt32(1)))result.Add((r.GetInt32(0),r.GetInt32(1)));
        return result;
    }
    private async Task Drain(IProgress<double> progress,CancellationToken ct,HashSet<int>? pageIds=null)
    {
        var tasks=Pending();
        if(pageIds!=null)tasks.RemoveAll(t=>!pageIds.Contains(t.Id));
        int done=0;
        foreach(var window in tasks.Chunk(50).Chunk(Math.Clamp(config.Workers,1,4)))
        {
            var results=await Task.WhenAll(window.Select(async group=>{
                var ids=group.Select(t=>t.Id.ToString()).ToArray();
                var rows=(await Pilot.Read("info/batch",ids,ct))["items"]!.AsArray().ToDictionary(x=>x!["id"]!.GetValue<int>(),x=>x!);
                return (group,rows);
            }));
            foreach(var (group,rows) in results)
            {
                batches++;
                foreach(var (id,kind) in group)
                {
                    ct.ThrowIfCancellationRequested();
                    try
                    {
                        var data=rows.GetValueOrDefault(id)??await Pilot.Read("info/"+id,null,ct);
                        if(data["id"]!.GetValue<int>()!=id||data["type"]!.GetValue<int>()!=kind)throw new InvalidDataException("Unexpected ID or category");
                        SaveTitle(data,id,kind,ct);
                    }
                    catch(Exception e)when(e is not OperationCanceledException){errors.Add($"{id}: {e.GetType().Name}");}
                    progress.Report(10+89.0*++done/tasks.Count);
                }
            }
        }
    }
    private void Flush()
    {
        while(Get("SELECT folder FROM notify LIMIT 1") is string dir)
        {
            monitor.ReportFileSystemChanged(dir);
            Exec("DELETE FROM notify WHERE folder=$0",dir);
        }
    }
    internal static async Task Run(bool pilot,IProgress<double> progress,CancellationToken ct,ILibraryMonitor monitor)
    {
        using var guard=await Enter(ct);
        using var job=new Sync(Plugin.Current.Configuration,monitor);
        var started=DateTimeOffset.UtcNow;
        int resumed=job.Pending().Count;
        try
        {
            bool resumePilot=job.Get("SELECT value FROM state WHERE key='incomplete'")=="pilot";
            pilot|=resumePilot;
            job.Exec("INSERT OR REPLACE INTO state VALUES('incomplete',$0)",pilot?"pilot":"daily");
            job.Flush();
            if(!resumePilot || job.Get("SELECT value FROM state WHERE key='discovered'")!="yes")
            {
                foreach(int kind in job.enabled.Order())await job.Discover(kind,pilot,ct);
                if(job.Get("SELECT value FROM state WHERE key='port'")!=job.config.Port.ToString())
                    job.Commit(()=>{
                        job.Exec("INSERT OR IGNORE INTO pending SELECT id,kind FROM titles");
                        job.Exec("INSERT OR REPLACE INTO state VALUES('port',$0)",job.config.Port);
                    });
                if(pilot)job.Exec("INSERT OR REPLACE INTO state VALUES('discovered','yes')");
            }
            await job.Drain(progress,ct);
            job.Flush();
            if(job.errors.Count>0)throw new InvalidDataException("Lift: "+string.Join(", ",job.errors.Take(5)));
            job.Exec("DELETE FROM state WHERE key IN ('incomplete','discovered')");
            progress.Report(100);
        }
        catch(Exception ex) when(ex is not OperationCanceledException)
        {
            if(job.errors.Count==0)job.errors.Add(ex.GetType().Name);
            throw;
        }
        finally
        {
            var report=new {started,ended=DateTimeOffset.UtcNow,pilot,resumed,job.pages,job.batches,job.changed,job.writes,
                outsidePilot=job.skipped,pending=job.Pending().Count,job.errors};
            File.WriteAllText(Path.Combine(job.root,"sync.json"),JsonSerializer.Serialize(report));
        }
    }
}
