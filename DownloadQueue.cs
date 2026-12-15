using System.Text.Json;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.MediaEncoding;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Lift;

public sealed class DownloadQueue(ILibraryManager library, ILibraryMonitor monitor, IMediaEncoder encoder,
    ILogger<DownloadQueue> log):BackgroundService
{
    private sealed record Job(Guid Id,DownloadRequest Request,string Name)
    {
        public string State {get;set;}="Ожидает";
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
        lock(jobs)return jobs.AsEnumerable().Reverse().Select(j=>new{j.Id,j.Name,j.State,j.Percent,
            j.Request.Codec,j.Request.Height,j.Request.Voice,CanCancel=j.State is "Ожидает" or "Загрузка"}).ToArray();
    }
    public bool Add(DownloadRequest r,string name)
    {
        var stem=DownloadCatalog.Stem(r.Season,r.Episode);
        lock(jobs)
        {
            if(file!=Path.Combine(Plugin.Current.Configuration.Root,"downloads.json")||jobs.Count(j=>j.State is "Ожидает" or "Загрузка")>=20||
                jobs.Any(j=>j.Request==r&&j.State is "Ожидает" or "Загрузка"))return false;
            if(jobs.Count>=80)jobs.RemoveAt(jobs.FindIndex(j=>j.State is not ("Ожидает" or "Загрузка")));
            var job=new Job(Guid.NewGuid(),r,name+(r.Episode=="0"?"":" · "+stem));
            jobs.Add(job);
            try{Save();}catch{jobs.Remove(job);throw;}
            if(wake.CurrentCount==0)wake.Release();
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
                        HttpRequestException or TaskCanceledException=>"Ошибка сети",
                        IOException or UnauthorizedAccessException=>"Ошибка записи или файл уже существует",
                        _=>"Ошибка сборки видео"};
                    log.LogWarning("Lift download {Job} failed ({Reason})",job.Id,ex.GetType().Name);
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
        var audio=streams.Audio.ElementAtOrDefault(r.Audio);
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
                using var timeout=CancellationTokenSource.CreateLinkedTokenSource(ct);
                timeout.CancelAfter(TimeSpan.FromMinutes(2));
                using var response=await Source.Http.GetAsync(url,HttpCompletionOption.ResponseHeadersRead,timeout.Token);
                if((int)response.StatusCode is 429 or >=500)
                {
                    var retry=response.Headers.RetryAfter;
                    var delay=retry?.Delta??(retry?.Date-DateTimeOffset.UtcNow)??TimeSpan.Zero;
                    retryAt=DateTimeOffset.UtcNow+(delay>TimeSpan.FromMinutes(1)?delay:TimeSpan.FromMinutes(1));
                }
                response.EnsureSuccessStatusCode();
                var free=PreviewImport.Available(work);
                if(free.HasValue && free.Value<writer.Position+(path==audioPath?new FileInfo(videoPath).Length:0)+1024L*1024*1024)
                    throw new IOException("Insufficient free space");
                var before=writer.Position;
                await response.Content.CopyToAsync(writer,timeout.Token);
                if(writer.Position==before)throw new InvalidDataException();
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
            try{monitor.ReportFileSystemChanged(output);}
            catch(Exception){log.LogWarning("Lift download saved, refresh library manually");}
        }
        finally
        {
            Cleanup();
            Directory.Delete(work,false);
        }
    }
}
