using Microsoft.Extensions.Caching.Memory;
using System.Text.Json.Nodes;

namespace Lift;

internal static class NextEpisode
{
    private sealed record Playing(int Id,int Season,string Label,long Duration);
    private static readonly MemoryCache Cache=new(new MemoryCacheOptions{SizeLimit=512});
    private static readonly SemaphoreSlim Warmers=new(2,2);

    internal static void Register(Guid item,string path,long? duration)
    {
        if(duration is not >0)return;
        var parts=path.Split('/');
        if(parts.Length!=6||!int.TryParse(parts[2],out int id)||!int.TryParse(parts[3],out int season)
            ||season==0&&parts[4]=="0")return;
        Cache.Set(item,new Playing(id,season,parts[4],duration.Value),
            new MemoryCacheEntryOptions().SetSize(1).SetAbsoluteExpiration(TimeSpan.FromHours(5)));
    }
    internal static void Progress(Guid item,long? position)
    {
        if(position is not >0||!Cache.TryGetValue(item,out Playing? playing)||playing==null)return;
        var remaining=playing.Duration-position.Value;
        if(remaining<0||remaining>TimeSpan.FromSeconds(42).Ticks)return;
        lock(Cache)
        {
            if(Cache.TryGetValue((item,"warming"),out _)||!Warmers.Wait(0))return;
            Cache.Set((item,"warming"),true,new MemoryCacheEntryOptions().SetSize(1).SetAbsoluteExpiration(TimeSpan.FromMinutes(1)));
        }
        _=Warm(playing);
    }
    private static async Task Warm(Playing playing)
    {
        try
        {
            using var timeout=new CancellationTokenSource(TimeSpan.FromSeconds(10));
            var playlist=await LiftRequests.Read($"playlist?id={playing.Id}",null,timeout.Token);
            if(playlist["seasons"] is not JsonArray seasons)return;
            var next=EpisodeOrder.Following(seasons,playing.Season,playing.Label);
            if(next is {} ep)await PlaybackController.Prepare(playing.Id,ep.Season,ep.Label,timeout.Token,true);
        }
        catch(Exception){ /* Optional prefetch must never interrupt the current stream. */ }
        finally{Warmers.Release();}
    }
}
