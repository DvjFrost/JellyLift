using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Caching.Memory;
using MediaBrowser.Controller.Library;
using MediaBrowser.Model.Dto;
using MediaBrowser.Model.Entities;
using System.Text.Json.Nodes;
using System.Text.Json;

namespace Lift;

internal static class CardTracks
{
    private sealed record Probe(MediaStream[] Streams,string? Container,long? Ticks,TrackLabels.Labels Labels);
    private static readonly TrackStore Store=new();

    private static async Task PrepareCached(int id,int season,string episode,Uri uri,Guid item,TrackLabels.Labels previous,IServiceScopeFactory factory)
    {
        try
        {
            using var timeout=new CancellationTokenSource(TimeSpan.FromSeconds(20));
            if(await PlaybackController.Prepare(id,season,episode,timeout.Token,true)==null)return;
            var current=TrackLabels.Lookup(uri.AbsolutePath);
            if(current==null||TrackStore.Same(previous.Audio,previous.Subs,current.Audio,current.Subs))return;
            using var scope=factory.CreateScope();
            await Load(new BaseItemDto{Id=item},new MediaSourceInfo{Path=uri.AbsoluteUri},uri,
                scope.ServiceProvider,timeout.Token,true);
        }
        catch(Exception){ /* The player retries on demand. */ }
        finally{Warmers.Release();}
    }
    private static readonly SemaphoreSlim Warmers=new(2,2);
    private static async Task Warm(IServiceScopeFactory factory,Guid item,string key,string path)
    {
        try
        {
            using var timeout=new CancellationTokenSource(TimeSpan.FromSeconds(35));
            using var scope=factory.CreateScope();
            var services=scope.ServiceProvider;
            var file=services.GetRequiredService<ILibraryManager>().GetItemById(item);
            if(file==null)return;
            var manager=services.GetRequiredService<IMediaSourceManager>();
            var probed=(await manager.GetPlaybackMediaSources(file,null!,true,false,timeout.Token)).FirstOrDefault(s=>s.Path==path);
            if(probed!=null&&probed.MediaStreams.Any(s=>s.Type==MediaStreamType.Audio))Remember(key,probed);
        }
        catch(Exception){ /* Playback can retry when background probing is unavailable. */ }
        finally{Loaded.Remove((key,"pending"));Warmers.Release();}
    }
    private static void Remember(string key,MediaSourceInfo source)
    {
        var labels=TrackLabels.Lookup(new Uri(source.Path!).AbsolutePath);
        if(labels==null)return;
        if(source.Container=="hls" && labels.Audio.Length>0 &&
           source.MediaStreams.Count(s=>s.Type==MediaStreamType.Audio)!=labels.Audio.Length)return;
        if(Plugin.Current.Configuration.Subtitles && labels.Subs.Length>0 &&
           source.MediaStreams.Count(s=>s.Type==MediaStreamType.Subtitle && s.IsExternal)<labels.Subs.Distinct().Count())return;
        var snapshot=new Probe(source.MediaStreams.ToArray(),source.Container,source.RunTimeTicks,labels);
        Store.Save(Plugin.Current.Configuration.Root,key,JsonSerializer.SerializeToUtf8Bytes(snapshot));
    }
    private static readonly MemoryCache Loaded=new(new MemoryCacheOptions{SizeLimit=512});
    private static readonly SemaphoreSlim[] Locks=Enumerable.Range(0,64).Select(_=>new SemaphoreSlim(1,1)).ToArray();
    public static async Task Load(BaseItemDto dto,MediaSourceInfo source,Uri uri,IServiceProvider services,CancellationToken ct,bool refresh=false,Action<TrackLabels.Labels>? onCached=null)
    {
        var c=Plugin.Current.Configuration;
        var key=$"v1/{uri.AbsolutePath}/{dto.Id}/{c.Codec}/{c.Height}/{c.Subtitles}";
        var gate=Locks[(dto.Id.GetHashCode()&int.MaxValue)%Locks.Length];
        using var timeout=CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(25));
        var token=timeout.Token;
        if(!await gate.WaitAsync(TimeSpan.FromSeconds(10),ct))return;
        try
        {
            var file=services.GetRequiredService<ILibraryManager>().GetItemById(dto.Id);
            if(file?.Path==null||!file.Path.EndsWith(".strm",StringComparison.OrdinalIgnoreCase))return;
            var relative=Path.GetRelativePath(c.Root,file.Path);
            if(relative.StartsWith("..")||Path.IsPathRooted(relative))return;
            var parts=uri.AbsolutePath.Split('/');
            if(parts.Length!=6||parts[5]!="play"||!int.TryParse(parts[2],out int id)||id<=0)return;
            if(!int.TryParse(parts[3],out int season))return;
            if(!refresh && Store.Read(c.Root,key) is byte[] data)
            {
                Probe? snapshot=null;
                try{snapshot=JsonSerializer.Deserialize<Probe>(data);}
                catch(JsonException){ /* Rebuild an unreadable snapshot. */ }
                if(snapshot is {Streams.Length:>0,Labels:not null} &&
                   !snapshot.Streams.Any(s=>s.IsExternal && s.Path!=null && !File.Exists(s.Path)))
                {
                    Traffic.Current.Add(new(Cards:1));
                    onCached?.Invoke(snapshot.Labels);
                    TrackLabels.Restore(uri.AbsolutePath,snapshot.Labels);
                    source.MediaStreams=snapshot.Streams.ToList();
                    source.Container=snapshot.Container;
                    if(snapshot.Ticks>0)source.RunTimeTicks=dto.RunTimeTicks=snapshot.Ticks;
                    dto.MediaStreams=snapshot.Streams;
                    if(!Loaded.TryGetValue((key,"check"),out _) && Warmers.Wait(0))
                    {
                        Loaded.Set((key,"check"),true,new MemoryCacheEntryOptions().SetSize(1).SetAbsoluteExpiration(TimeSpan.FromSeconds(10)));
                        var factory=services.GetRequiredService<IServiceScopeFactory>();
                        var item=dto.Id;
                        var previous=snapshot.Labels;
                        _=Task.Run(()=>PrepareCached(id,season,parts[4],uri,item,previous,factory));
                    }
                    return;
                }
            }
            var media=await LiftRequests.Read($"playlist?id={id}",null,token,!refresh);
            if(media["seasons"] is JsonArray seasons)
                media=seasons.FirstOrDefault(s=>s?["season"]?.ToString()==parts[3])?["episodes"]?.AsArray()
                    .FirstOrDefault(e=>e?["episode_label"]?.ToString()==parts[4]||e?["episode"]?.ToString()==parts[4]);
            if(media==null)return;

            int addedSubtitles=0;
            async Task Subtitles()
            {
                if(!c.Subtitles||media["cc"] is not JsonArray tracks)return;
                var paths=new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                await Parallel.ForEachAsync(tracks.ToArray(),new ParallelOptions{MaxDegreeOfParallelism=2,CancellationToken=token},async (t,ctVtt)=>
                {
                    var name=t?["name"]?.ToString()??"";
                    string lang=name.StartsWith("Рус")?"ru":name.StartsWith("Укр")?"uk":name.StartsWith("Eng")?"en":"und";
                    bool forced=name.Contains("форс",StringComparison.OrdinalIgnoreCase)||name.Contains("forced",StringComparison.OrdinalIgnoreCase);
                    var path=Path.ChangeExtension(file.Path,lang+(forced?".forced":"")+".vtt");
                    lock(paths)if(!paths.Add(path))return;
                    if(File.Exists(path)||!Uri.TryCreate(t?["url"]?.ToString(),UriKind.Absolute,out var url) ||
                        url.Scheme!="https" || !url.IsDefaultPort || !(url.Host.EndsWith(".infronix.ws")||url.Host.EndsWith(".llff.ws"))) return;
                    try
                    {
                        using var response=await Source.Http.GetAsync(url,HttpCompletionOption.ResponseHeadersRead,token);
                        if(!response.IsSuccessStatusCode)return;
                        await response.Content.LoadIntoBufferAsync(5_000_000,token);
                        var text=await response.Content.ReadAsStringAsync(token);
                        if(!text.TrimStart('\uFEFF').StartsWith("WEBVTT"))return;
                        await File.WriteAllTextAsync(path+".part",text,token);
                        File.Move(path+".part",path);
                        Interlocked.Exchange(ref addedSubtitles,1);
                    }
                    catch(Exception ex) when(ex is HttpRequestException or IOException)
                    {
                        services.GetRequiredService<ILogger<TrackLabels>>().LogDebug("Lift VTT skipped {Id} {Language}",id,lang);
                    }
                });
            }
            await Task.WhenAll(Subtitles(),PlaybackController.Prepare(id,season,parts[4],token,refresh));
            // Reuse the server's existing track indices while warming the playback probe.
            if(!refresh && addedSubtitles==0 && source.Container=="hls" && c.Codec is "h264" or "auto" &&
                media["audio"]?["names"] is JsonArray {Count:>0} audio &&
                source.MediaStreams.Count(s=>s.Type==MediaStreamType.Audio)==audio.Count &&
                source.MediaStreams.Any(s=>s.Type==MediaStreamType.Video))
            {
                TrackLabels.Remember(uri.AbsolutePath,media,true);
                dto.MediaStreams=source.MediaStreams.ToArray();
                Remember(key,source);
                if(!Loaded.TryGetValue((key,"pending"),out _)&&Warmers.Wait(0))
                {
                    Loaded.Set((key,"pending"),true,new MemoryCacheEntryOptions().SetSize(1).SetAbsoluteExpiration(TimeSpan.FromSeconds(40)));
                    _=Warm(services.GetRequiredService<IServiceScopeFactory>(),dto.Id,key,source.Path!);
                }
                return;
            }
            // Jellyfin assigns the final stream indices after detecting external subtitles and probing the HLS.
            var manager=services.GetRequiredService<IMediaSourceManager>();
            var probed=(await manager.GetPlaybackMediaSources(file,null!,true,false,token)).FirstOrDefault(s=>s.Path==source.Path);
            if(probed==null||!probed.MediaStreams.Any(s=>s.Type==MediaStreamType.Audio))return;
            source.MediaStreams=probed.MediaStreams;
            source.Container=probed.Container;
            source.RunTimeTicks=probed.RunTimeTicks;
            dto.MediaStreams=probed.MediaStreams.ToArray();
            dto.RunTimeTicks=probed.RunTimeTicks;
            TrackLabels.Remember(uri.AbsolutePath,media,probed.Container=="hls");
            Remember(key,probed);
        }
        catch(Exception ex) when(!ct.IsCancellationRequested)
        {
            services.GetRequiredService<ILogger<TrackLabels>>().LogWarning("Lift card {Id}: {Error}",dto.Id,ex.GetType().Name);
        }
        finally{gate.Release();}
    }
}
