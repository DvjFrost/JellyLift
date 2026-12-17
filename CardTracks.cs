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
    private sealed record Probe(byte[] Streams,string? Container,long? Ticks);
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
        var snapshot=new Probe(JsonSerializer.SerializeToUtf8Bytes(source.MediaStreams),source.Container,source.RunTimeTicks);
        Loaded.Set(key,snapshot,new MemoryCacheEntryOptions().SetSize(1).SetAbsoluteExpiration(TimeSpan.FromMinutes(5)));
    }
    private static readonly MemoryCache Loaded=new(new MemoryCacheOptions{SizeLimit=512});
    private static readonly SemaphoreSlim[] Locks=Enumerable.Range(0,64).Select(_=>new SemaphoreSlim(1,1)).ToArray();
    public static async Task Load(BaseItemDto dto,MediaSourceInfo source,Uri uri,IServiceProvider services,CancellationToken ct)
    {
        var c=Plugin.Current.Configuration;
        var key=$"{dto.Id}/{c.Codec}/{c.Height}/{c.Subtitles}";
        var gate=Locks[(dto.Id.GetHashCode()&int.MaxValue)%Locks.Length];
        using var timeout=CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(25));
        var token=timeout.Token;
        if(!await gate.WaitAsync(TimeSpan.FromSeconds(10),ct))return;
        try
        {
            if(Loaded.TryGetValue(key,out Probe? snapshot)&&snapshot!=null)
            {
                var streams=JsonSerializer.Deserialize<MediaStream[]>(snapshot.Streams)!;
                source.MediaStreams=streams.ToList();
                source.Container=snapshot.Container;
                source.RunTimeTicks=dto.RunTimeTicks=snapshot.Ticks;
                dto.MediaStreams=streams;
                return;
            }
            var file=services.GetRequiredService<ILibraryManager>().GetItemById(dto.Id);
            if(file?.Path==null||!file.Path.EndsWith(".strm",StringComparison.OrdinalIgnoreCase))return;
            var relative=Path.GetRelativePath(c.Root,file.Path);
            if(relative.StartsWith("..")||Path.IsPathRooted(relative))return;
            var parts=uri.AbsolutePath.Split('/');
            if(parts.Length!=6||parts[5]!="play"||!int.TryParse(parts[2],out int id)||id<=0)return;
            var media=await Source.Get($"playlist?id={id}",token);
            if(media["seasons"] is JsonArray seasons)
                media=seasons.FirstOrDefault(s=>s?["season"]?.ToString()==parts[3])?["episodes"]?.AsArray()
                    .FirstOrDefault(e=>e?["episode_label"]?.ToString()==parts[4]||e?["episode"]?.ToString()==parts[4]);
            if(media==null)return;
            if(!int.TryParse(parts[3],out int season))return;
            bool addedSubtitles=false;
            async Task Subtitles()
            {
                if(!c.Subtitles||media["cc"] is not JsonArray tracks)return;
                var paths=new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                foreach(var t in tracks)
                {
                    var name=t?["name"]?.ToString()??"";
                    string lang=name.StartsWith("Рус")?"ru":name.StartsWith("Укр")?"uk":name.StartsWith("Eng")?"en":"und";
                    bool forced=name.Contains("форс",StringComparison.OrdinalIgnoreCase)||name.Contains("forced",StringComparison.OrdinalIgnoreCase);
                    var path=Path.ChangeExtension(file.Path,lang+(forced?".forced":"")+".vtt");
                    if(!paths.Add(path)||File.Exists(path)||!Uri.TryCreate(t?["url"]?.ToString(),UriKind.Absolute,out var url) ||
                        url.Scheme!="https" || !url.IsDefaultPort || !(url.Host.EndsWith(".infronix.ws")||url.Host.EndsWith(".llff.ws"))) continue;
                    try
                    {
                        using var response=await Source.Http.GetAsync(url,HttpCompletionOption.ResponseHeadersRead,token);
                        if(!response.IsSuccessStatusCode)continue;
                        await response.Content.LoadIntoBufferAsync(5_000_000,token);
                        var text=await response.Content.ReadAsStringAsync(token);
                        if(!text.TrimStart('\uFEFF').StartsWith("WEBVTT"))continue;
                        await File.WriteAllTextAsync(path+".part",text,token);
                        File.Move(path+".part",path);
                        addedSubtitles=true;
                    }
                    catch(Exception ex) when(ex is HttpRequestException or IOException)
                    {
                        services.GetRequiredService<ILogger<TrackLabels>>().LogDebug("Lift VTT skipped {Id} {Language}",id,lang);
                    }
                }
            }
            await Task.WhenAll(Subtitles(),PlaybackController.Prepare(id,season,parts[4],token));
            // Reuse the server's existing track indices while warming the playback probe.
            if(!addedSubtitles && source.Container=="hls" && c.Codec is "h264" or "auto" &&
                media["audio"]?["names"] is JsonArray {Count:>0} audio &&
                source.MediaStreams.Count(s=>s.Type==MediaStreamType.Audio)==audio.Count &&
                source.MediaStreams.Any(s=>s.Type==MediaStreamType.Video))
            {
                TrackLabels.Remember(uri.AbsolutePath,media,true);
                dto.MediaStreams=source.MediaStreams.ToArray();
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
