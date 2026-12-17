using System.Reflection;
using System.Runtime.ExceptionServices;
using System.Text.Json;
using System.Text.RegularExpressions;
using MediaBrowser.Controller.MediaEncoding;
using MediaBrowser.Model.MediaInfo;
using MediaBrowser.Model.Entities;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Lift;

public class ProbeCache:DispatchProxy
{
    private IMediaEncoder encoder=null!;
    private ILogger<ProbeCache> log=null!;
    private static readonly MemoryCache Results=new(new MemoryCacheOptions{SizeLimit=32*1024*1024});
    private static readonly SemaphoreSlim[] Locks=Enumerable.Range(0,128).Select(_=>new SemaphoreSlim(1,1)).ToArray();
    internal static void Register(IServiceCollection services)
    {
        var descriptor=services.LastOrDefault(x=>!x.IsKeyedService&&x.ServiceType==typeof(IMediaEncoder));
        if(descriptor==null)return;
        services.Remove(descriptor);
        services.Add(ServiceDescriptor.Describe(typeof(IMediaEncoder),sp=>{
            var inner=(IMediaEncoder)(descriptor.ImplementationInstance??descriptor.ImplementationFactory?.Invoke(sp)
                ??ActivatorUtilities.CreateInstance(sp,descriptor.ImplementationType!));
            var proxy=Create<IMediaEncoder,ProbeCache>();
            var cache=(ProbeCache)proxy;
            cache.encoder=inner;
            cache.log=sp.GetRequiredService<ILogger<ProbeCache>>();
            return proxy;
        },descriptor.Lifetime));
    }

    protected override object? Invoke(MethodInfo? method,object?[]? args)
    {
        if(method?.Name==nameof(IMediaEncoder.GetMediaInfo)&&args is [MediaInfoRequest req,CancellationToken ct]
            &&Uri.TryCreate(req.MediaSource?.Path,UriKind.Absolute,out var url)&&url.Host=="127.0.0.1"
            &&url.Port==Plugin.Current?.Configuration.Port&&url.Scheme=="http"&&url.Query==""
            &&Regex.IsMatch(url.AbsolutePath,@"^/Lift/\d+/\d+/\d+(-\d+)?/play$"))
            return Probe(req,url,ct);
        try{return method!.Invoke(encoder,args);}
        catch(TargetInvocationException e)when(e.InnerException!=null)
        {
            ExceptionDispatchInfo.Capture(e.InnerException).Throw();
            throw;
        }
    }

    private async Task<MediaInfo> Probe(MediaInfoRequest req,Uri url,CancellationToken ct)
    {
        var c=Plugin.Current.Configuration;
        var key=(url.AbsoluteUri,c.Codec,c.Height,req.ExtractChapters,req.MediaType,JsonSerializer.Serialize(TrackLabels.Lookup(url.AbsolutePath)));
        var gate=Locks[(key.GetHashCode()&int.MaxValue)%Locks.Length];
        await gate.WaitAsync(ct);
        try
        {
            if(Results.TryGetValue(key,out byte[]? bytes)&&bytes!=null)
            {
                var parts=url.AbsolutePath.Split('/');
                if(int.TryParse(parts[2],out int id)&&int.TryParse(parts[3],out int season)
                    &&await PlaybackController.Prepare(id,season,parts[4],ct)!=null)
                {
                    var cached=JsonSerializer.Deserialize<MediaInfo>(bytes);
                    if(cached!=null)return cached;
                }
            }
            var info=await encoder.GetMediaInfo(req,ct);
            if(info.MediaStreams.Any(x=>x.Type==MediaStreamType.Audio)&&info.MediaStreams.Any(x=>x.Type==MediaStreamType.Video))
            {
                try
                {
                    var data=JsonSerializer.SerializeToUtf8Bytes(info);
                    if(JsonSerializer.Deserialize<MediaInfo>(data)?.MediaStreams.Count==info.MediaStreams.Count)
                        Results.Set(key,data,new MemoryCacheEntryOptions().SetSize(data.Length).SetAbsoluteExpiration(TimeSpan.FromMinutes(5)));
                }
                catch(Exception ex)when(ex is JsonException or NotSupportedException)
                {log.LogDebug("Lift probe cache skipped: {Reason}",ex.GetType().Name);}
            }
            return info;
        }
        finally{gate.Release();}
    }
}
