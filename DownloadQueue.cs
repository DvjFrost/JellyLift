using System.Text.Json;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.MediaEncoding;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Lift;

public sealed class DownloadQueue(ILibraryManager library, LiftLibraries libraries, IMediaEncoder encoder,
    ILogger<DownloadQueue> log):BackgroundService
{
    private sealed record Job(Guid Id,DownloadRequest Request,string Name)
    {
        public string State {get;set;}="Ожидает";
        public Guid? Batch {get;init;}
        public int Percent {get;set;}
    }
    private readonly List<Job> jobs=[];
    private readonly SemaphoreSlim wake=new(0,1);
    private CancellationTokenSource? active;
    private Job? current;
    private string file="";
    private DateTimeOffset retryAt;
    private void Save()
    {
        File.WriteAllText(file+".tmp",JsonSerializer.Serialize(jobs));
        File.Move(file+".tmp",file,true);
    }
    public object Status()
    {
        lock(jobs)return jobs.OrderBy(j=>j.State switch{"Загрузка"=>0,"Ожидает"=>1,_=>2})
            .Select(j=>new{j.Id,j.Name,j.State,j.Percent,j.Batch,
            j.Request.Codec,j.Request.Height,j.Request.Voice,CanCancel=j.State is "Ожидает" or "Загрузка"}).ToArray();
    }
    public int Add(DownloadRequest[] selection,string name,string root,bool series)
    {
        var batch=selection.Length>1?Guid.NewGuid():(Guid?)null;
        var pending=new List<Job>();
        foreach(var r in selection)
        {
            var stem=DownloadCatalog.Stem(r.Season,r.Episode);
            var path=series?Path.Combine(root,name,$"Season {r.Season:00}",stem):Path.Combine(root,name,name);
            if(File.Exists(path+(r.Codec=="h264"?".mp4":".mkv")))continue;
            pending.Add(new Job(Guid.NewGuid(),r,name+(series?" · "+stem:"")){Batch=batch});
        }
        lock(jobs)
        {
            if(file!=Path.Combine(Plugin.Current.Configuration.Root,"downloads.json"))return 0;
            var activeJobs=jobs.Where(j=>j.State is "Ожидает" or "Загрузка").ToArray();
            if(activeJobs.Select(j=>j.Batch??j.Id).Distinct().Count()>=20)return 0;
            static object Key(DownloadRequest r)=>(r.Destination,r.Id,r.Season,r.Episode,r.Codec=="h264");
            var existing=activeJobs.Select(j=>Key(j.Request)).ToHashSet();
            pending.RemoveAll(j=>existing.Contains(Key(j.Request)));
            if(pending.Count==0)return 0;
            var start=jobs.Count;
            jobs.AddRange(pending);
            try{Save();}catch{jobs.RemoveRange(start,pending.Count);throw;}
            if(wake.CurrentCount==0)wake.Release();
            return pending.Count;
        }
    }
    public int ClearHistory()
    {
        lock(jobs)
        {
            var before=jobs.ToArray();
            int count=jobs.RemoveAll(j=>DownloadSelection.Clearable(j.State));
            if(count==0)return 0;
            try{Save();}catch{jobs.Clear();jobs.AddRange(before);throw;}
            return count;
        }
    }
    public bool RemoveHistory(Guid id)
    {
        lock(jobs)
        {
            var i=jobs.FindIndex(j=>j.Id==id);
            if(i<0||jobs[i].State is "Ожидает" or "Загрузка")return false;
            var row=jobs[i];
            jobs.RemoveAt(i);
            try{Save();}catch{jobs.Insert(i,row);throw;}
            return true;
        }
    }
    public bool CancelBatch(Guid batch)
    {
        lock(jobs)
        {
            var pending=jobs.Where(j=>j.Batch==batch&&j.State is "Ожидает" or "Загрузка").ToArray();
            if(pending.Length==0)return false;
            if(current?.Batch==batch)active?.Cancel();
            foreach(var j in pending)j.State="Отменено";
            Save();
            return true;
        }
    }
    public bool Cancel(Guid id)
    {
        lock(jobs)
        {
            var j=jobs.Find(j=>j.Id==id);
            if(j==null||j.State is not ("Ожидает" or "Загрузка"))return false;
            if(current==j)active?.Cancel();
            j.State="Отменено";Save();return true;
        }
    }
    protected override async Task ExecuteAsync(CancellationToken ct)
    {
        while(Plugin.Current==null)await Task.Delay(500,ct);
        try
        {
            var root=Plugin.Current.Configuration.Root;
            Directory.CreateDirectory(root);
            lock(jobs)
            {
                var path=Path.Combine(root,"downloads.json");
                if(File.Exists(path))jobs.AddRange(JsonSerializer.Deserialize<List<Job>>(File.ReadAllText(path))??[]);
                foreach(var j in jobs.Where(j=>j.State=="Загрузка"))j.State="Ожидает";
                file=path;
            }
            Job[] completed;
            lock(jobs)completed=jobs.Where(j=>j.State=="Готово").ToArray();
            if(completed.Length>0)
            {
                await Task.Delay(12000,ct);
                var knownTitles=new Dictionary<int,LocalTitle>();
                var folders=library.GetVirtualFolders();
                foreach(var job in completed)
                {
                    try
                    {
                        var r=job.Request;
                        if(!knownTitles.TryGetValue(r.Id,out var title))
                        {
                            title=DownloadCatalog.Find(null,r.Id).SingleOrDefault();
                            if(title==null)continue;
                            knownTitles.Add(r.Id,title);
                        }
                        var dest=DownloadLibraries.Resolve(folders,root,r.Destination,title.Series);
                        if(dest==null)continue;
                        var prefix=Path.Combine(dest,title.Name);
                        var output=(title.Series?Path.Combine(prefix,$"Season {r.Season:00}",DownloadCatalog.Stem(r.Season,r.Episode)):Path.Combine(prefix,title.Name))+(r.Codec=="h264"?".mp4":".mkv");
                        if(File.Exists(output)&&library.FindByPath(output,false)==null)await Index(job,title,dest,output,ct);
                    }
                    catch(Exception e)when(!ct.IsCancellationRequested){log.LogWarning("Lift local recovery {Reason}",e.GetType().Name);}
                }
            }
            while(!ct.IsCancellationRequested)
            {
                Job? job;
                using var source=CancellationTokenSource.CreateLinkedTokenSource(ct);
                lock(jobs)
                {
                    job=jobs.FirstOrDefault(j=>j.State=="Ожидает");
                    if(job!=null){current=job;active=source;job.State="Загрузка";job.Percent=0;}
                }
                if(job==null){await wake.WaitAsync(ct);continue;}
                var state="Готово";
                try{await Run(job,source.Token);}
                catch(OperationCanceledException)when(source.IsCancellationRequested){state=ct.IsCancellationRequested?"Ожидает":"Отменено";}
                catch(Exception ex)
                {
                    state=ex switch{
                        InvalidDataException=>"Поток или библиотека недоступны",
                        HttpRequestException {StatusCode: {} status}=>$"Ошибка сети · HTTP {(int)status}",
                        HttpRequestException or OperationCanceledException or HttpIOException=>"Ошибка сети",
                        IOException or UnauthorizedAccessException=>"Ошибка записи или файл уже существует",
                        _=>"Ошибка сборки видео"};
                    if(ex is HttpRequestException {StatusCode: System.Net.HttpStatusCode.TooManyRequests}) retryAt=DateTimeOffset.UtcNow.AddMinutes(1);
                    log.LogWarning("Lift download {Job} failed at {Percent}% ({Reason}, HTTP {Status})",job.Id,job.Percent,ex.GetType().Name,(int?)(ex as HttpRequestException)?.StatusCode);
                }
                lock(jobs){if(job.State!="Отменено")job.State=state;active=null;current=null;Save();}
            }
        }
        catch(OperationCanceledException)when(ct.IsCancellationRequested){}
        catch(Exception ex)
        {
            lock(jobs)file="";
            log.LogError("Lift queue stopped ({Reason})",ex.GetType().Name);
        }
    }
    private async Task Index(Job job,LocalTitle title,string root,string output,CancellationToken ct)
    {
        try
        {
            var folder=Path.GetDirectoryName(output)!;
            var top=title.Series?Path.GetDirectoryName(folder)!:folder;
            void Copy(string src,string dst)
            {
                if(File.Exists(src)&&!File.Exists(dst))File.Copy(src,dst);
            }
            foreach(var name in new[]{title.Series?"tvshow.nfo":"movie.nfo","poster.jpg","fanart.jpg"})
                Copy(Path.Combine(title.Directory,name),Path.Combine(top,name));
            if(title.Series)
            {
                var src=Path.Combine(title.Directory,Path.GetFileName(folder));
                foreach(var name in new[]{"season.nfo","poster.jpg",Path.GetFileNameWithoutExtension(output)+".nfo"})
                    Copy(Path.Combine(src,name),Path.Combine(folder,name));
            }
        }
        catch(Exception e){log.LogWarning("Lift local metadata {Reason}",e.GetType().Name);}
        try{await libraries.IndexLocal(root,output,ct);}
        catch(Exception e){log.LogWarning("Lift local index {Id}: {Reason}",job.Id,e.Message);}
    }
    private static string Child(string parent,string name)
    {
        if(name is "" or "." or ".."||Path.GetFileName(name)!=name)throw new InvalidDataException();
        var dir=Directory.CreateDirectory(Path.Combine(parent,name));
        if(dir.Attributes.HasFlag(FileAttributes.ReparsePoint))throw new InvalidDataException();
        return dir.FullName;
    }
    private async Task Run(Job job,CancellationToken ct)
    {
        var wait=retryAt-DateTimeOffset.UtcNow;
        if(wait>TimeSpan.Zero)await Task.Delay(wait,ct);
        var r=job.Request;
        var t=DownloadCatalog.Find(null,r.Id).SingleOrDefault()??throw new InvalidDataException();
        var root=DownloadLibraries.Resolve(library.GetVirtualFolders(),Plugin.Current.Configuration.Root,r.Destination,t.Series)
            ??throw new InvalidDataException();
        var streams=await DownloadCatalog.Streams(t,r.Season,r.Episode,r.Codec,ct);
        var video=streams.Video.FirstOrDefault(v=>v.Height==r.Height)??throw new InvalidDataException();
        var audio=streams.Audio.ElementAtOrDefault(DownloadSelection.VoiceIndex(streams.Audio.Select(a=>a.Name).ToArray(),r.Audio,r.Voice));
        if(audio==null||audio.Name!=r.Voice)throw new InvalidDataException();
        var dir=Path.Combine(root,t.Name);
        if(t.Series)dir=Path.Combine(dir,$"Season {r.Season:00}");
        var stem=t.Series?DownloadCatalog.Stem(r.Season,r.Episode):t.Name;
        var mp4=r.Codec=="h264";
        var output=Path.Combine(dir,stem+(mp4?".mp4":".mkv"));
        if(File.Exists(output))throw new IOException();
        async Task<Uri[]> Parts(LiftTrack track)
        {
            if(r.Codec!="h264"||track.Parts.Length==0)return track.Parts;
            var url=track.Parts.Single();
            return LiftStreams.Segments(await Source.Http.GetStringAsync(url,ct),url);
        }
        var v=await Parts(video);
        var a=await Parts(audio);
        var work=Child(root,".lift-"+job.Id.ToString("N"));
        var videoPath=Path.Combine(work,"video.part");
        var audioPath=Path.Combine(work,"audio.part");
        var temp=Path.Combine(work,"output.part");
        int done=0;
        async Task Fetch(Uri[] urls,string path)
        {
            await using var writer=new FileStream(path,FileMode.CreateNew,FileAccess.Write,FileShare.None,131072,true);
            foreach(var url in urls)
            {
                await Task.Delay(500,ct);
                var free=PreviewImport.Available(work);
                if(free.HasValue && free.Value<writer.Position+(path==audioPath?new FileInfo(videoPath).Length:0)+1024L*1024*1024)
                    throw new IOException("Insufficient free space");
                await SegmentReader.Read(Source.Http,url,writer,ct,(attempt,reason,delay)=>
                {
                    retryAt=DateTimeOffset.UtcNow+delay;
                    log.LogWarning("Lift {Job} segment {Segment} retry {Attempt} after {Seconds}s ({Reason})",
                        job.Id,done+1,attempt,delay.TotalSeconds,reason);
                });
                job.Percent=++done*95/(v.Length+a.Length);
            }
        }
        // A stopped server may have left this job's private staging files behind.
        void Cleanup()
        {
            foreach(var p in new[]{videoPath,audioPath,temp})File.Delete(p);
        }
        Cleanup();
        try
        {
            await Fetch(v,videoPath);
            if(a.Length>0)await Fetch(a,audioPath);
            if(PreviewImport.Available(work) is long free && free<new FileInfo(videoPath).Length+(a.Length>0?new FileInfo(audioPath).Length:0)+1024L*1024*1024)throw new IOException();
            await StreamMux.Remux(encoder.EncoderPath,videoPath,a.Length>0?audioPath:null,temp,r.Voice,mp4,ct);
            lock(jobs)
            {
                ct.ThrowIfCancellationRequested();
                var target=Child(root,t.Name);
                if(t.Series)Child(target,$"Season {r.Season:00}");
                File.Move(temp,output);
                job.Percent=100;
                job.State="Готово";
            }
            await Index(job,t,root,output,ct);
        }
        finally
        {
            Cleanup();
            Directory.Delete(work,false);
        }
    }
}
