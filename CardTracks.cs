using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Caching.Memory;
using MediaBrowser.Controller.Library;
using MediaBrowser.Model.Dto;
using MediaBrowser.Model.Entities;
using System.Text.Json.Nodes;

namespace Lift;

internal static class CardTracks
{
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
            if(Loaded.TryGetValue(key,out _) && source.MediaStreams.Any(s=>s.Type==MediaStreamType.Audio))return;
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
            if(c.Subtitles&&media["cc"] is JsonArray tracks)
            {
                foreach(var t in tracks)
                {
                    var name=t?["name"]?.ToString()??"";
                    string lang=name.StartsWith("Рус")?"ru":name.StartsWith("Укр")?"uk":name.StartsWith("Eng")?"en":"und";
                    bool forced=name.Contains("форс",StringComparison.OrdinalIgnoreCase)||name.Contains("forced",StringComparison.OrdinalIgnoreCase);
                    var path=Path.ChangeExtension(file.Path,lang+(forced?".forced":"")+".vtt");
                    if(File.Exists(path)||!Uri.TryCreate(t?["url"]?.ToString(),UriKind.Absolute,out var url) ||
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
                    }
                    catch(Exception ex) when(ex is HttpRequestException or IOException)
                    {
                        services.GetRequiredService<ILogger<TrackLabels>>().LogDebug("Lift VTT skipped {Id} {Language}",id,lang);
                    }
                }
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
            Loaded.Set(key,true,new MemoryCacheEntryOptions().SetSize(1).SetAbsoluteExpiration(TimeSpan.FromMinutes(10)));
        }
        catch(Exception ex) when(!ct.IsCancellationRequested)
        {
            services.GetRequiredService<ILogger<TrackLabels>>().LogWarning("Lift card {Id}: {Error}",dto.Id,ex.GetType().Name);
        }
        finally{gate.Release();}
    }
}
