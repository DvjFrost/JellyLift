using System.Text.Json.Nodes;
using System.Xml.Linq;
using MediaBrowser.Controller.Library;
using Microsoft.Extensions.Logging;

namespace MediaBrowser.Controller.Library
{
    public class ILibraryMonitor { public void ReportFileSystemChanged(string dir){} }
    public class ILibraryManager { public FileInfo? GetItemById(Guid guid)=>null; }
    public record FileInfo(string Path);
}
namespace MediaBrowser.Model.Tasks
{
    public interface IScheduledTask{}
    public interface ITaskManager{void QueueScheduledTask<T>();}
    public enum TaskTriggerInfoType{DailyTrigger}
    public class TaskTriggerInfo {public TaskTriggerInfoType Type;public long TimeOfDayTicks;}
}
namespace Lift
{
    public class Enrich
    {
        public Enrich(ILogger<Enrich> log,ILibraryManager library,ILibraryMonitor monitor){}
        public Task Process(string[] paths,IProgress<double> p,CancellationToken ct,bool incremental)=>Task.CompletedTask;
    }
    public class Settings
    {
        public string Root=Path.GetFullPath(".lab/tests/"+Guid.NewGuid()),EnabledCategories="series";
        public int Workers=2,Port=8096;
        public bool IncludeNewTitles,AllowFull,AutoTmdb=true;
    }
    public class Plugin { public static Plugin Current=new();public Settings Configuration=new(); }
    public class Pilot
    {
        public record Category(string Api,string Folder,bool Series,int Count);
        public static Category[] Categories=Enumerable.Range(1,7).Select(i=>new Category(i==3?"series":"other","Series",true,1)).ToArray();
        public static int batches,firstPages;
        public static bool interrupt=true,extra=false,failBatch=false,failRecord=false,repeat=false,shortPage=false;
        static JsonNode Row(int id,bool detail=false)=>new JsonObject{
            ["name"]="Test "+id,["type"]=3,["year"]=2025,["id"]=id,
            ["info"]=new JsonObject{["description"]=detail?"Full plot":null},
            ["episodes"]=new JsonObject{["1"]=detail?new JsonArray("1","2"):new JsonArray("1")}};
        public static Task<JsonNode> Read(string url,string[]? ids,CancellationToken ct)
        {
            if(url=="info/1")return Task.FromResult(Row(1,true));
            if(ids!=null)
            {
                if(failBatch){failBatch=false;throw new OperationCanceledException();}
                Interlocked.Increment(ref batches);
                if(failRecord&&ids.Contains("103"))
                {
                    failRecord=false;
                    var items=ids.Select(id=>Row(int.Parse(id))).ToArray();
                    items.Last()["name"]="";
                    return Task.FromResult<JsonNode>(new JsonObject{["items"]=new JsonArray(items)});
                }
                return Task.FromResult<JsonNode>(new JsonObject{["items"]=new JsonArray(ids.Select(id=>Row(int.Parse(id))).ToArray())});
            }
            if(int.Parse(url.Split("page=")[1].Split('&')[0])>2)return Task.FromResult<JsonNode>(new JsonArray());
            bool first=url.Contains("page=1&");
            if(first)firstPages++;
            if(!first&&interrupt)throw new OperationCanceledException();
            var feed=Enumerable.Range(first?1:101,first?100:3).ToList();
            if(shortPage&&first)feed.RemoveAt(99);
            if(repeat&&!first)feed=Enumerable.Range(1,100).ToList();
            if(extra&&first){feed.Insert(35,104);feed.RemoveAt(100);}
            return Task.FromResult<JsonNode>(new JsonArray(feed.Select(id=>Row(id)).ToArray()));
        }
    }
    class Program
    {
        static async Task Main()
        {
            BatchTests.Run();
            SelectionTests.Run();
            var previous=Enumerable.Range(1,100).Select(i=>new Sync.Feed(i,"initial")).ToArray();
            var moved=previous.Where(x=>x.Id%7==0).Reverse().ToList();
            var reordered=moved.Concat(previous.Where(x=>x.Id%7!=0)).ToList();
            reordered.Insert(0,new Sync.Feed(101,"new"));
            if(Sync.Anchor(reordered,previous)!=moved.Count+1||
               Sync.Anchor(previous.Select(x=>x with{Hash="changed"}).ToList(),previous)!=0||
               Sync.Anchor(previous.Reverse().ToList(),previous)!=100||
               Sync.Anchor(previous.Take(29).ToList(),previous)!=-1||
               Sync.Anchor(previous.ToList(),previous)!=0)throw new Exception("feed overlap");
            Console.WriteLine("PASS promoted series, changed hashes, reordered feed and insufficient overlap");
            await StreamTests.Run();
            await SegmentTests.Run();
            await PipelineTests.Run();
            if(TitleMatch.Names("Мумия возвращается / Мумия 2").Length!=2||
                TitleMatch.Score(["Стажёр"],["The Intern"],"Стажер","The Intern")!=3)throw new Exception("metadata checks");
            if(!SeasonPlan.IsAbsolute([(1,[1,2,3]),(2,[5,4,0])])||SeasonPlan.IsAbsolute([(1,[1,2]),(2,[1,2])])||
               SeasonPlan.IsAbsolute([(1,[1,2]),(2,[4,5])]))throw new Exception("absolute sequence");
            var tail=SeasonPlan.Build(["S08E01","S08E02","S08E03","S08E00"],8,[1,2],null);
            var span=SeasonPlan.Build(["S02E16-E17","S02E18"],2,[1,2,3],15);
            if(tail.Entries.Count!=2||tail.Issues.Count!=2||span.Last!=18||span.Offset!=15||
               !span.Entries[0].Numbers.SequenceEqual(new long[]{1,2})||
               SeasonPlan.Build(["S01E01-E03"],1,[1,3],null).Entries.Count!=0||
               SeasonPlan.Build(["S02E16"],2,[1,2],15).Entries.Count!=0||
               SeasonPlan.Build(["S01E01-E02","S01E02"],1,[1,2],null).Entries.Count!=0)
                throw new Exception("episode mapping");
            Console.WriteLine("PASS extra, zero, combined, absolute, partial and overlapping episodes");
            await TrafficTests.Run();
            SQLitePCL.Batteries_V2.Init();
            var c=Plugin.Current.Configuration;
            Directory.CreateDirectory(c.Root);
            using(var store=new TrackStore())
            {
                store.Save(c.Root,"a","cached"u8.ToArray());
                store.Save(c.Root,"b","https://cdn/test"u8.ToArray());
            }
            using(var store=new TrackStore())
                if(!store.Read(c.Root,"a").AsSpan().SequenceEqual("cached"u8)||store.Read(c.Root,"b")!=null||
                   store.Read(c.Root,"other")!=null)throw new Exception("track cache");
            if(TrackStore.Same(["A"],[],["A","B"],[])||TrackStore.Same(["A","B"],[],["B","A"],[])||
               TrackStore.Same([],["en"],[],["en","ru"])||!TrackStore.Same(["A"],["en"],["A"],["en"]))
                throw new Exception("track change detection");
            Console.WriteLine("PASS persistent track cache and URL exclusion");
            var user=Guid.NewGuid();
            Preferences.Voice(c.Root,user,17,"2. LostFilm");
            if(Preferences.Voice(c.Root,Guid.NewGuid(),17)!=null||Preferences.Voice(c.Root,user,18)!=null||
                Preferences.Select(["LostFilm","Дубляж"],Preferences.Voice(c.Root,user,17),"Дубляж")!=0||
                Preferences.Select(["Карусель","HDRezka Studio"],"LostFilm","HDRezka, Карусель")!=1||
                Preferences.Select(["Студия","Студия"],"Студия","")!=-1||
                Preferences.Limit([new(){DeviceId="a",Height=480}],"b",720)!=720||
                Preferences.Limit([new(){DeviceId="a",Height=1080}],"a",720)!=1080)
                throw new Exception("playback preferences");
            Console.WriteLine("PASS device isolation, voice persistence, reordered tracks, ambiguous and missing voice");
            var m=new ILibraryMonitor();
            var p=new Progress<double>();
            Task Full()=>Sync.Full(p,default,m);
            int Count()=>Directory.GetFiles(c.Root,"tvshow.nfo",SearchOption.AllDirectories).Length;
            try{await Full();throw new Exception("guard");}catch(InvalidOperationException){}
            c.AllowFull=true;
            try{await Full();throw new Exception("interrupt");}catch(OperationCanceledException){}
            if(Count()!=100)throw new Exception("first");
            int pages=Pilot.firstPages;
            Pilot.interrupt=false;
            await Full();
            if(Count()!=103||Pilot.firstPages!=pages||Pilot.batches!=3)throw new Exception("resume");
            var dir=Path.Combine(c.Root,"Pilot","Series","Test 1 (2025) [Lift-1]");
            await Sync.Card(1,Path.GetFileName(dir),c,m,default);
            if(!File.Exists(Path.Combine(dir,"Season 01","S01E02.strm")))throw new Exception("episode");
            await Sync.Run(false,p,default,m);
            if(Pilot.batches!=3)throw new Exception("idle");
            Pilot.extra=c.IncludeNewTitles=true;
            await Sync.Run(false,p,default,m);
            if(Count()!=104)throw new Exception("feed");
            c.Port=8097;
            await Sync.Run(false,p,default,m);
            if(XElement.Load(Path.Combine(dir,"tvshow.nfo")).Element("plot")?.Value!="Full plot")throw new Exception("plot");
            var snapshot=Count();
            if(await PreviewImport.Count(3,default)!=103||Count()!=snapshot)throw new Exception("preview");
            c.Root=Path.GetFullPath(".lab/tests/"+Guid.NewGuid());
            Pilot.extra=false;
            Pilot.failBatch=true;
            try{await Full();throw new Exception("missing cancellation");}catch(OperationCanceledException){}
            int reads=Pilot.firstPages;
            Pilot.extra=true;
            Pilot.failRecord=true;
            await Full();
            if(Pilot.firstPages!=reads||Count()!=103||!Directory.Exists(Path.Combine(c.Root,"Pilot","Series","Test 100 (2025) [Lift-100]")))
                throw new Exception("staged page and retry");
            Console.WriteLine("PASS preview without import, interrupted batch, changed order and single-record retry");
            c.Root=Path.GetFullPath(".lab/tests/"+Guid.NewGuid());
            Pilot.extra=false;
            Pilot.shortPage=true;
            try{await Full();throw new Exception("short feed");}catch(InvalidDataException){}
            Pilot.shortPage=false;Pilot.repeat=true;
            try{await Full();throw new Exception("repeated page");}catch(InvalidDataException){}
            Pilot.repeat=false;
            await Full();
            if(Count()!=103)throw new Exception("resume after bad page");
            Console.WriteLine("PASS short and repeated page detection and recovery");
            Console.WriteLine("PASS guard, 100+3 resume, card episode, idle, feed insertion, plot retention");
        }
    }
}
