using MediaBrowser.Controller.Persistence;
using Microsoft.Extensions.Logging;
using Jellyfin.Api.Extensions;
using MediaBrowser.Controller;
using MediaBrowser.Controller.Plugins;
using MediaBrowser.Model.Entities;
using MediaBrowser.Model.Dto;
using MediaBrowser.Model.MediaInfo;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Filters;
using Microsoft.Extensions.DependencyInjection;
using System.Collections.Concurrent;
using System.Text.Json.Nodes;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Caching.Memory;

namespace Lift;

public sealed class Registration : IPluginServiceRegistrator
{
    public void RegisterServices(IServiceCollection services, IServerApplicationHost host)
    {
        var persistenceDescriptor = services.LastOrDefault(x => !x.IsKeyedService && x.ServiceType == typeof(IItemPersistenceService));
        if (persistenceDescriptor is not null)
        {
            services.Remove(persistenceDescriptor);
            services.Add(ServiceDescriptor.Describe(typeof(IItemPersistenceService), sp =>
            {
                var inner = (IItemPersistenceService)(persistenceDescriptor.ImplementationInstance ?? persistenceDescriptor.ImplementationFactory?.Invoke(sp)
                    ?? ActivatorUtilities.CreateInstance(sp, persistenceDescriptor.ImplementationType!));
                return new LibraryBatchPersistence(inner, sp.GetRequiredService<ILogger<LibraryBatchPersistence>>());
            }, persistenceDescriptor.Lifetime));
        }
        ProbeCache.Register(services);
        services.AddHostedService<TrafficWriter>();
        services.AddHostedService<ResumeLift>();
        services.AddTransient<Enrich>();
        services.AddHostedService<CardRefresh>();
        services.AddSingleton<LiftLibraries>();
        services.AddHostedService(sp=>sp.GetRequiredService<LiftLibraries>());
        services.AddSingleton<DownloadQueue>();
        services.AddHostedService(sp=>sp.GetRequiredService<DownloadQueue>());
        services.Configure<MvcOptions>(options => { options.Filters.Add(new DashboardConfigurationFilter());options.Filters.Add(new VoiceFilter());options.Filters.Add(new TrackLabels()); });
    }
}

internal sealed class TrackLabels : IAsyncResultFilter
{
    internal sealed record Labels(string[] Audio, string[] Subs);
    private static readonly ConcurrentDictionary<string,Labels> Cache = new();

    internal static Labels? Lookup(string path)=>Cache.GetValueOrDefault(path);
    internal static void Restore(string path,Labels labels)=>Cache.TryAdd(path,labels);

    internal static void Remember(string path, JsonNode media, bool hls)
    {
        var audio = media["audio"]?["names"]?.AsArray();
        var subs = media["cc"]?.AsArray();
        Cache[path] = new(
            hls && audio != null ? audio.Select(n=>n?.ToString() ?? "").ToArray() : [],
            subs?.Select(t=>t?["name"]?.ToString() ?? "").ToArray() ?? []);
    }

    public async Task OnResultExecutionAsync(ResultExecutingContext context, ResultExecutionDelegate next)
    {
        var value = (context.Result as ObjectResult)?.Value;
        var item = value as BaseItemDto;
        var sources = (value as PlaybackInfoResponse)?.MediaSources ?? item?.MediaSources;
        var compact = new HashSet<MediaStream>(ReferenceEqualityComparer.Instance);
        if (sources != null)
        foreach (var source in sources)
        {
            if (!Uri.TryCreate(source.Path, UriKind.Absolute, out var uri) ||
                uri.Host!="127.0.0.1" || uri.Port!=Plugin.Current.Configuration.Port ||
                !uri.AbsolutePath.StartsWith("/Lift/",StringComparison.Ordinal)) continue;
            Labels? labels=null;
            if(item!=null && context.HttpContext.Request.Method=="GET")
                await CardTracks.Load(item,source,uri,context.HttpContext.RequestServices,context.HttpContext.RequestAborted,onCached:x=>labels=x);
            if (labels==null && !Cache.TryGetValue(uri.AbsolutePath,out labels))
            {
                // Item details can be requested before the first playback after restart.
                var parts=uri.AbsolutePath.Split('/');
                if(parts.Length!=6 || parts[5]!="play" || !int.TryParse(parts[2],out int id) || id<=0
                    || !int.TryParse(parts[3],out int season)) continue;
                var episode=parts[4];
                using var timeout=CancellationTokenSource.CreateLinkedTokenSource(context.HttpContext.RequestAborted);
                timeout.CancelAfter(TimeSpan.FromSeconds(4));
                try
                {
                    var media=await Source.Get($"playlist?id={parts[2]}",timeout.Token);
                    if(season!=0 || media["seasons"] is JsonArray)
                        media=media["seasons"]?.AsArray().FirstOrDefault(s=>s?["season"]?.ToString()==season.ToString())?
                            ["episodes"]?.AsArray().FirstOrDefault(e=>e?["episode_label"]?.ToString()==episode ||
                                e?["episode"]?.ToString()==episode);
                    if(media==null) continue;
                    Remember(uri.AbsolutePath,media,source.Container=="hls");
                    labels=Cache[uri.AbsolutePath];
                }
                catch(Exception ex) when(ex is HttpRequestException or OperationCanceledException or System.Text.Json.JsonException or InvalidOperationException)
                {
                    continue;
                }
            }
            Apply(source.MediaStreams,labels,compact);
            var request=context.HttpContext.Request;
            VoiceFilter.Apply(context.HttpContext,source,uri,labels.Audio,value as PlaybackInfoResponse);
            var cfg=Plugin.Current.Configuration;
            int limit=Preferences.Limit(cfg.DeviceLimits??[],context.HttpContext.User.GetDeviceId(),cfg.Height);
            var android=context.HttpContext.User.GetClient()?.Contains("Android",StringComparison.OrdinalIgnoreCase)==true
                || request.Headers.Authorization.ToString().Contains("Jellyfin for Android",StringComparison.OrdinalIgnoreCase)
                || request.Headers.UserAgent.ToString().Contains("Jellyfin-Android",StringComparison.OrdinalIgnoreCase);
            var localAddress=context.HttpContext.Connection.LocalIpAddress?.MapToIPv4().ToString();
            var localAndroid=android && request.Host.Host==localAddress && request.Host.Port==uri.Port;
            if(value is PlaybackInfoResponse && VoiceFilter.UseServer(context.HttpContext,source,android))
            {
                if(source.SupportsTranscoding&&!string.IsNullOrEmpty(source.TranscodingUrl))
                {
                    source.SupportsDirectPlay=false;
                    source.SupportsDirectStream=false;
                    if(source.DefaultAudioStreamIndex is int index)
                        source.TranscodingUrl=System.Text.RegularExpressions.Regex.Replace(source.TranscodingUrl,
                            @"(?i)([?&]AudioStreamIndex=)-?\d+",m=>m.Groups[1].Value+index);
                }
                context.HttpContext.RequestServices.GetRequiredService<ILogger<TrackLabels>>()
                    .LogInformation("Lift server playback {Path}, HLS available {Available}",uri.AbsolutePath,!string.IsNullOrEmpty(source.TranscodingUrl));
            }
            else if(value is PlaybackInfoResponse && source.Container=="hls" &&
               (localAndroid || (!android && request.Headers.UserAgent.ToString().Contains("Chrome/"))) &&
               Plugin.Current.Configuration.Codec is "auto" or "h264" &&
               PlaybackController.ForDevice(uri.AbsolutePath,limit,out string? master) && master!=null)
            {
                var tracks=source.MediaStreams.Where(s=>s.Type==MediaStreamType.Audio).OrderBy(s=>s.Index).ToArray();
                var selected=Array.FindIndex(tracks,s=>s.Index==source.DefaultAudioStreamIndex);
                var lines=master.Split('\n');
                if(selected>=0 && lines.Count(l=>l.StartsWith("#EXT-X-MEDIA:TYPE=AUDIO"))==tracks.Length)
                {
                    int index=0;
                    for(int j=0;j<lines.Length;j++)
                        if(lines[j].StartsWith("#EXT-X-MEDIA:TYPE=AUDIO"))
                        {
                            string flag=index++==selected ? "YES" : "NO";
                            lines[j]=System.Text.RegularExpressions.Regex.Replace(lines[j],@",(DEFAULT|AUTOSELECT)=(YES|NO)",",$1="+flag);
                        }
                    master=string.Join("\n",lines);
                }
                var ticket=Guid.NewGuid();
                PlaybackController.Manifests.Set(ticket,master,new MemoryCacheEntryOptions()
                    .SetSize(1).SetAbsoluteExpiration(TimeSpan.FromMinutes(5)));
                var origin=localAndroid ? $"{request.Scheme}://{request.Host}" : "";
                source.Path=$"{origin}{request.PathBase}/Lift/direct/{ticket}/master.m3u8";
                source.SupportsDirectPlay=true;
                source.SupportsDirectStream=false;
                source.SupportsTranscoding=false;
                source.IsRemote=false;
                source.Container="m3u8";
            }
            if(item?.MediaStreams!=null && sources.Count()==1) Apply(item.MediaStreams,labels,compact);
        }
        if (compact.Count > 0 && context.Result is ObjectResult result)
        {
            // DisplayTitle is computed by Jellyfin. Override only the selected tracks in this response.
            var defaults = context.HttpContext.RequestServices.GetRequiredService<IOptions<JsonOptions>>().Value.JsonSerializerOptions;
            var options = new JsonSerializerOptions(defaults);
            options.TypeInfoResolver = (defaults.TypeInfoResolver ?? new DefaultJsonTypeInfoResolver()).WithAddedModifier(info =>
            {
                if (info.Type != typeof(MediaStream)) return;
                var field = info.Properties.FirstOrDefault(p => p.Name.Equals("DisplayTitle", StringComparison.OrdinalIgnoreCase));
                if (field?.Get is not { } original) return;
                field.Get = obj => obj is MediaStream stream && compact.Contains(stream) ? stream.Title : original(obj);
            });
            context.Result = new JsonResult(value, options) { StatusCode = result.StatusCode };
        }
        if(item!=null && context.HttpContext.Request.Method=="GET" && item.Type.ToString() is "Series" or "Season" or "Movie" or "Episode")
            CardRefresh.Request(item.Id);
        await next();
    }

    private static void Apply(IEnumerable<MediaStream> streams, Labels labels, HashSet<MediaStream> compact)
    {
            // FFprobe assigns non-contiguous indices to HLS audio streams.
            var audio=streams.Where(s=>s.Type==MediaStreamType.Audio).OrderBy(s=>s.Index).ToArray();
            if(audio.Length==labels.Audio.Length)
                for(int i=0;i<audio.Length;i++)
                    if(!string.IsNullOrWhiteSpace(labels.Audio[i]))
                    {
                        audio[i].Title=labels.Audio[i].Trim();
                        compact.Add(audio[i]);
                    }
            foreach(var sub in streams.Where(s=>s.Type==MediaStreamType.Subtitle && s.IsExternal))
            {
                string prefix=sub.Language switch { "rus" or "ru"=>"Рус", "ukr" or "uk"=>"Укр", "eng" or "en"=>"Eng", _=>"" };
                if(prefix.Length==0) continue;
                var matches=labels.Subs.Where(n=>n.StartsWith(prefix,StringComparison.OrdinalIgnoreCase) &&
                    (n.Contains("форс",StringComparison.OrdinalIgnoreCase) || n.Contains("forced",StringComparison.OrdinalIgnoreCase))==sub.IsForced).ToArray();
                if(matches.Length==1)
                {
                    sub.Title=matches[0].Trim();
                    compact.Add(sub);
                }
            }
    }
}
