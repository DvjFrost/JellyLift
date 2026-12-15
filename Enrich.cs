using MediaBrowser.Controller.Providers;
using MediaBrowser.Model.Tasks;
using MediaBrowser.Providers.Plugins.Tmdb;
using System.Xml.Linq;
using System.Text.RegularExpressions;
using System.Globalization;
using Microsoft.Extensions.Logging;

namespace Lift;

public sealed class Enrich(ILogger<Enrich> log, MediaBrowser.Controller.Library.ILibraryManager library, MediaBrowser.Controller.Library.ILibraryMonitor monitor,IProviderManager providers,MediaBrowser.Model.IO.IFileSystem fileSystem) : IScheduledTask
{
    public string Key => "LiftEnrich";
    public string Name => "Lift · TMDB для библиотеки";
    public string Category => "Lift";
    public string Description => "Заполнить пропуски в NFO и оформить карточки и сезоны. После завершения запустите сканирование.";
    public IEnumerable<TaskTriggerInfo> GetDefaultTriggers() => [];
    private readonly TmdbClientManager tm = new();
    private record Match(int Id,string? Plot,string? Poster,string? Back,double Rating);
    private static void Fill(XElement x,string key,string? field)
    {
        if(string.IsNullOrWhiteSpace((string?)x.Element(key)) && !string.IsNullOrWhiteSpace(field))
            x.SetElementValue(key,field);
    }
    private static void Save(string path,XElement xml)
    {
        if(File.Exists(path)&&XNode.DeepEquals(XElement.Load(path),xml))return;
        var tmp=path+".lift-tmp";
        xml.Save(tmp);
        for(int i=0;;i++)
        {
            try{File.Move(tmp,path,true);break;}
            catch(Exception e) when(i<4 && e is UnauthorizedAccessException or IOException){Thread.Sleep(75);}
        }
    }

    private async Task<Match?> Find(XElement x,bool show,CancellationToken ct)
    {
        if(!int.TryParse((string?)x.Element("year"),out int year)||year<1880)return null;
        var local=TitleMatch.Names((string?)x.Element("title"));
        var orig=TitleMatch.Names((string?)x.Element("originaltitle"));
        var found=new Dictionary<int,(Match hit,int score)>();
        void Add(int id,string? name,string? original,string? plot,string? poster,string? back,double rating)
        {
            int score=TitleMatch.Score(local,orig,name,original);
            if(score>0)found[id]=(new Match(id,plot,poster,back,rating),score);
        }
        foreach(var query in orig.Concat(local).DistinctBy(TitleMatch.Norm).Take(5))
        {
            await Task.Delay(150,ct);
            if(show)
            {
                foreach(var t in await tm.SearchSeriesAsync(query,"ru","RU",year,ct)??[])
                    if(t.FirstAirDate?.Year==year)Add(t.Id,t.Name,t.OriginalName,t.Overview,t.PosterPath,t.BackdropPath,t.VoteAverage);
            }
            else
            {
                foreach(var t in await tm.SearchMovieAsync(query,year,"ru","RU",ct)??[])
                    if(t.ReleaseDate?.Year==year)Add(t.Id,t.Title,t.OriginalTitle,t.Overview,t.PosterPath,t.BackdropPath,t.VoteAverage);
            }
            if(found.Count==1&&found.Values.First().score==3)return found.Values.First().hit;
        }
        if(!show&&found.Count==0&&orig.Length>0&&local.Length>0&&TitleMatch.Norm(orig[0])!=TitleMatch.Norm(local[0]))
        {
            await Task.Delay(150,ct);
            foreach(var t in await tm.SearchMovieAsync(orig[0],"ru",ct)??[])
                if(t.ReleaseDate is {} date&&Math.Abs(date.Year-year)==1&&TitleMatch.Score(local,orig,t.Title,t.OriginalTitle)==3)
                    Add(t.Id,t.Title,t.OriginalTitle,t.Overview,t.PosterPath,t.BackdropPath,t.VoteAverage);
        }
        if(found.Count==1)return found.Values.First().hit;
        var both=found.Values.Where(v=>v.score==3).ToArray();
        return both.Length==1?both[0].hit:null;
    }

    private async Task Details(string dir,XElement doc,bool show,int id,CancellationToken ct)
    {
        var tv=show?await tm.GetSeriesAsync(id,"ru","ru,en,null","RU",ct):null;
        var film=show?null:await tm.GetMovieAsync(id,"ru","ru,en,null","RU",ct);
        if((tv?.Id??film?.Id)!=id)throw new InvalidDataException("TMDB ID");
        Fill(doc,"plot",tv?.Overview??film?.Overview);
        var images=new List<Task>{Image(dir,"fanart","w780",tv?.BackdropPath??film?.BackdropPath,ct)};
        if(library.FindByPath(show?dir:Path.Combine(dir,"movie.strm"),show)?.HasImage(MediaBrowser.Model.Entities.ImageType.Primary,0)!=true)
            images.Add(Image(dir,"poster","w500",tv?.PosterPath??film?.PosterPath,ct));
        var genres=tv?.Genres??film?.Genres;
        if(genres!=null&&!doc.Elements("genre").Any())
            foreach(var genre in genres)doc.Add(new XElement("genre",genre.Name));
        if(film?.BelongsToCollection is {} collection&&!doc.Elements("set").Any())
        {
            doc.Add(new XElement("set",new XElement("name",collection.Name)));
            Fill(doc,"tmdbcollectionid",collection.Id.ToString());
        }
        if(!doc.Elements("actor").Any())
        {
            var cast=tv?.Credits?.Cast?.Select(a=>(a.Name,a.Character,a.ProfilePath,a.Order,a.Id))
                ??film?.Credits?.Cast?.Select(a=>(a.Name,a.Character,a.ProfilePath,a.Order,a.Id));
            foreach(var person in (cast??[]).OrderBy(a=>a.Order).Take(12))
            {
                if(string.IsNullOrWhiteSpace(person.Name))continue;
                var actor=new XElement("actor",new XElement("name",person.Name),new XElement("role",person.Character),
                    new XElement("order",person.Order),new XElement("tmdbid",person.Id));
                if(person.ProfilePath!=null&&Regex.IsMatch(person.ProfilePath,@"^/[a-zA-Z0-9]+\.jpg$"))
                    actor.Add(new XElement("thumb","https://image.tmdb.org/t/p/w185"+person.ProfilePath));
                doc.Add(actor);
            }
        }
        var logo=(tv?.Images??film?.Images)?.Logos?.Where(l=>l.FilePath?.EndsWith(".png")==true)
            .OrderBy(l=>l.Iso_639_1 switch{"ru"=>0,"en"=>1,null=>2,_=>3}).ThenByDescending(l=>l.VoteAverage).FirstOrDefault();
        images.Add(Image(dir,"logo","w500",logo?.FilePath,ct));
        await Task.WhenAll(images);
    }

    private static readonly SemaphoreSlim ImageLimit=new(4);
    private async Task Image(string dir,string filename,string size,string? path,CancellationToken ct)
    {
        var png=filename=="logo";
        var file=Path.Combine(dir,filename+(png?".png":".jpg"));
        if(string.IsNullOrEmpty(path)||!Regex.IsMatch(path,png?@"^/[A-Za-z0-9]+\.png$":@"^/[A-Za-z0-9]+\.jpg$")||File.Exists(file)||File.Exists(Path.ChangeExtension(file,"png")))return;
        await ImageLimit.WaitAsync(ct);
        try
        {
            byte[]? bytes=null;
            foreach(var variant in new[]{size,"w500","w342"}.Distinct())
            {
                var content=await Source.Http.GetByteArrayAsync($"https://image.tmdb.org/t/p/{variant}{path}",ct);
                if(content.Length<100)continue;
                if(content.AsSpan().StartsWith(new byte[]{137,80,78,71,13,10,26,10}))file=Path.ChangeExtension(file,"png");
                else if(content[0]==255&&content[1]==216)file=Path.ChangeExtension(file,"jpg");
                else if(content.AsSpan().StartsWith("RIFF"u8)&&content.AsSpan(8).StartsWith("WEBP"u8))file=Path.ChangeExtension(file,"webp");
                else continue;
                if(File.Exists(file))return;
                bytes=content;
                break;
            }
            if(bytes==null)throw new InvalidDataException();
            await File.WriteAllBytesAsync(file+".part",bytes,ct);
            File.Move(file+".part",file);
        }
        catch(Exception ex) when(!ct.IsCancellationRequested){log.LogWarning("Lift artwork {Name}: {Reason}",filename,ex.GetType().Name);throw;}
        finally{ImageLimit.Release();}
    }

    private async Task<bool> Absolute(string dir,int id,(string path,int n)[] folders,List<string> notes,CancellationToken ct)
    {
        var all=new List<(int Season,int Number,string File)>();
        foreach(var (path,n) in folders.Where(f=>f.n>0))
        {
            foreach(var file in Directory.EnumerateFiles(path,"*.strm"))
            {
                var match=Regex.Match(Path.GetFileNameWithoutExtension(file),@"^S(\d+)E(\d+)$");
                if(!match.Success||!int.TryParse(match.Groups[1].Value,out var season)||season!=n||
                   !int.TryParse(match.Groups[2].Value,out var number))return false;
                all.Add((n,number,Path.ChangeExtension(file,"nfo")));
            }
        }
        if(folders.Any(f=>f.n==0)||!SeasonPlan.IsAbsolute(all.GroupBy(f=>f.Season).Select(g=>(g.Key,g.Select(f=>f.Number).ToArray()))))return false;
        var series=await tm.GetSeriesAsync(id,"ru","ru,en,null","RU",ct);
        var counts=series?.Seasons?.Where(s=>s.SeasonNumber>0).OrderBy(s=>s.SeasonNumber).ToArray();
        int total=all.Count(x=>x.Number>0);
        if(counts==null||counts.Sum(x=>x.EpisodeCount)!=total||counts.Where((s,i)=>s.SeasonNumber!=i+1||s.EpisodeCount<=0).Any())
        {
            notes.Add($"Сквозная нумерация · Lift {total}, TMDB {counts?.Sum(x=>x.EpisodeCount)}. Требуется проверка");
            return true;
        }
        var data=new List<(int Season,long Number,string? Title,string? Plot,string? Air)>();
        foreach(var group in counts)
        {
            await Task.Delay(250,ct);
            var season=await tm.GetSeasonAsync(id,group.SeasonNumber,"ru","ru,en,null","RU",ct);
            var ordered=season?.Episodes?.OrderBy(e=>e.EpisodeNumber).ToArray();
            if(season?.SeasonNumber!=group.SeasonNumber||ordered==null||ordered.Length!=group.EpisodeCount||
                ordered.Where((e,i)=>e.EpisodeNumber!=i+1).Any())
            {
                notes.Add($"Неполные данные TMDB для сезона {group.SeasonNumber}");
                return true;
            }
            data.AddRange(ordered.Select(e=>(group.SeasonNumber,e.EpisodeNumber,e.Name,e.Overview,e.AirDate?.ToString("yyyy-MM-dd"))));
        }
        foreach(var entry in all)
        {
            ct.ThrowIfCancellationRequested();
            if(entry.Number==0){notes.Add($"S{entry.Season:00}E00 · выпуск № 0");continue;}
            XElement Doc((int Season,long Number,string? Title,string? Plot,string? Air) e)
            {
                var x=new XElement("episodedetails",new XElement("season",entry.Season),new XElement("episode",entry.Number));
                Fill(x,"title",e.Title);Fill(x,"plot",e.Plot);Fill(x,"aired",e.Air);
                return x;
            }
            var expected=Doc(data[entry.Number-1]);
            if(File.Exists(entry.File))
            {
                var current=XElement.Load(entry.File);
                if(XNode.DeepEquals(current,expected))continue;
                var old=data.FindIndex(e=>e.Season==entry.Season&&e.Number==entry.Number);
                if(old<0||!XNode.DeepEquals(current,Doc(data[old])))continue;
                if(!File.Exists(entry.File+".pre07"))File.Copy(entry.File,entry.File+".pre07");
            }
            Save(entry.File,expected);
        }
        return true;
    }

    private async Task<bool> Seasons(string dir,int id,string lift,CancellationToken ct)
    {
        var notes=new List<string>();
        int? previous=null;
        int lastSeason=-1;
        var folders=Directory.GetDirectories(dir,"Season *")
            .Select(path=>(path,n:int.TryParse(Path.GetFileName(path).Split(' ').Last(),out var i)?i:-1))
            .Where(f=>f.n>=0).OrderBy(f=>f.n).ToArray();
        if(!await Absolute(dir,id,folders,notes,ct))
        foreach(var (sub,n) in folders)
        {
            if(lastSeason+1!=n||n<=1)previous=null;
            lastSeason=n;
            await Task.Delay(250,ct);
            var season=await tm.GetSeasonAsync(id,n,"ru","ru,en,null","RU",ct);
            if(season==null||season.SeasonNumber!=n||season.Episodes==null)
            {
                notes.Add($"S{n:00} · сезон не найден в TMDB");
                previous=null;
                continue;
            }
            var episodes=season.Episodes.ToDictionary(e=>e.EpisodeNumber);
            var plan=SeasonPlan.Build(Directory.EnumerateFiles(sub,"*.strm").Select(p=>Path.GetFileNameWithoutExtension(p)),n,episodes.Keys,previous);
            previous=plan.Last;
            notes.AddRange(plan.Issues);
            if(plan.Entries.Count==0)continue;
            var file=Path.Combine(sub,"season.nfo");
            var doc=File.Exists(file)?XElement.Load(file):new XElement("season");
            Fill(doc,"title",string.IsNullOrWhiteSpace(season.Name)?$"Сезон {n}":season.Name);
            Fill(doc,"seasonnumber",n.ToString());
            Fill(doc,"plot",season.Overview);
            Save(file,doc);
            await Image(sub,"poster","w342",season.PosterPath,ct);
            foreach(var entry in plan.Entries)
            {
                string ep=Path.Combine(sub,entry.Stem+".nfo");
                if(File.Exists(ep))continue;
                var parts=entry.Numbers.Select(i=>episodes[i]).ToArray();
                var x=new XElement("episodedetails",new XElement("season",n),new XElement("episode",entry.Start));
                Fill(x,"title",string.Join(" / ",parts.Select(e=>e.Name).Where(v=>!string.IsNullOrWhiteSpace(v))));
                Fill(x,"plot",string.Join("\n\n",parts.Select(e=>e.Overview).Where(v=>!string.IsNullOrWhiteSpace(v))));
                Fill(x,"aired",parts[0].AirDate?.ToString("yyyy-MM-dd"));
                Save(ep,x);
            }
        }
        var report=Path.Combine(Plugin.Current.Configuration.Root,"Pilot","numbering");
        Directory.CreateDirectory(report);
        var logPath=Path.Combine(report,id+"-"+lift+".txt");
        File.WriteAllLines(logPath+".tmp",notes);
        File.Move(logPath+".tmp",logPath,true);
        return notes.Count==0;
    }

    public async Task ExecuteAsync(IProgress<double> progress,CancellationToken ct)
    {
        await Sync.AllMetadata(this,monitor,progress,ct);
    }
    internal async Task Process(string[] paths,IProgress<double> progress,CancellationToken ct,bool incremental=false)
    {
        var root=Path.Combine(Plugin.Current.Configuration.Root,"Pilot");
        var count=0;
        var sync=new object();
        var report=Path.Combine(root,"tmdb-results.tsv");
        if(!File.Exists(report))File.WriteAllText(report,"Lift\tStatus\tTMDB\n");
        await Parallel.ForEachAsync(paths,new ParallelOptions{MaxDegreeOfParallelism=Math.Clamp(Plugin.Current.Configuration.Workers,1,4),CancellationToken=ct},async (file,token)=>{
            string status="unmatched",lift="",key="";
            try
            {
                var dir=Path.GetDirectoryName(file)!;
                var doc=XElement.Load(file);
                bool show=doc.Name=="tvshow";
                lift=doc.Elements("uniqueid").FirstOrDefault(x=>(string?)x.Attribute("type")=="lift")?.Value??"";
                if(!int.TryParse(lift,out int liftId)||liftId<=0)return;
                lift=liftId.ToString(CultureInfo.InvariantCulture);
                var known=doc.Elements("uniqueid").FirstOrDefault(x=>(string?)x.Attribute("type")=="tmdb");
                var hit=int.TryParse(known?.Value,out int existing)&&existing>0?new Match(existing,null,null,null,0):await Find(doc,show,token);
                if(hit==null)return;
                key=hit.Id.ToString();
                var old=doc.Elements("uniqueid").FirstOrDefault(x=>(string?)x.Attribute("type")=="tmdb");
                if(old!=null&&old.Value!=key){status="conflict";return;}
                if(old==null)doc.Add(new XElement("uniqueid",new XAttribute("type","tmdb"),key));
                Fill(doc,"plot",hit.Plot);
                if(hit.Rating>0)Fill(doc,"rating",hit.Rating.ToString("0.0",CultureInfo.InvariantCulture));
                if(old==null)Save(file,doc);
                bool failedImage=false;
                try{await Details(dir,doc,show,hit.Id,token);}catch(Exception ex)when(!token.IsCancellationRequested&&ex is HttpRequestException or InvalidDataException){failedImage=true;}
                Save(file,doc);
                var item=library.FindByPath(show?dir:Path.Combine(dir,"movie.strm"),show);
                if(item!=null)
                {
                    var options=new MetadataRefreshOptions(new DirectoryService(fileSystem)){
                        MetadataRefreshMode=MetadataRefreshMode.Default,ImageRefreshMode=MetadataRefreshMode.Default,
                        ReplaceAllImages=false,ReplaceAllMetadata=false,EnableRemoteContentProbe=false};
                    providers.QueueRefresh(item.Id,options,RefreshPriority.Low);
                }
                status=show&&!await Seasons(dir,hit.Id,lift,token)?"numbering":failedImage?"error":"matched";
            }
            catch(Exception ex)when(!token.IsCancellationRequested)
            {
                status="error";
                log.LogWarning("Lift TMDB {Id}: {Reason}",lift,ex.GetType().Name);
            }
            finally
            {
                lock(sync)
                {
                    if(!token.IsCancellationRequested)File.AppendAllText(report,$"{lift}\t{status}\t{key}\n");
                    progress.Report(100.0*++count/paths.Length);
                }
            }
        });
    }
}
