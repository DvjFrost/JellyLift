using System.Net;
using System.Net.Http.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Caching.Memory;

namespace Lift;

internal static class LiftRequests
{
    private static readonly SemaphoreSlim Gate=new(1,1);
    private static readonly MemoryCache Cache=new(new MemoryCacheOptions{SizeLimit=16*1024*1024});
    private static DateTimeOffset next, cooldown;
    private static int failures,interactive;
    private static async Task Enter(bool priority,CancellationToken ct,string? key)
    {
        if(priority)Interlocked.Increment(ref interactive);
        try
        {
            while(true)
            {
                await Gate.WaitAsync(ct);
                if(key!=null&&Cache.TryGetValue(key,out _))return;
                var delay=next-DateTimeOffset.UtcNow;
                if(delay>TimeSpan.Zero&&cooldown<=DateTimeOffset.UtcNow)
                {
                    try{await Task.Delay(delay,ct);}
                    catch{Gate.Release();throw;}
                }
                if(priority||Volatile.Read(ref interactive)==0)return;
                Gate.Release();
                await Task.Delay(25,ct);
            }
        }
        finally{if(priority)Interlocked.Decrement(ref interactive);}
    }

    internal static async Task<JsonNode> Read(string path,string[]? ids,CancellationToken ct,bool priority=false)
    {
        var cacheable=ids==null && (path.StartsWith("playlist?id=")||path.StartsWith("info/"));
        if(cacheable && Cache.TryGetValue(path,out string? hit)){Traffic.Current.Add(new(ApiHits:1));return JsonNode.Parse(hit!)!;}
        await Enter(priority,ct,cacheable?path:null);
        try
        {
            if(cacheable && Cache.TryGetValue(path,out hit)){Traffic.Current.Add(new(ApiHits:1));return JsonNode.Parse(hit!)!;}
            if(cooldown>DateTimeOffset.UtcNow)
                throw new HttpRequestException("Lift cooldown",null,HttpStatusCode.TooManyRequests);
            next=DateTimeOffset.UtcNow.AddMilliseconds(750);
            var url="https://api.llff.ws/"+path;
            using var response=ids==null ? await Source.Http.GetAsync(url,ct)
                : await Source.Http.PostAsJsonAsync(url,new {ids},ct);
            if(response.StatusCode==HttpStatusCode.TooManyRequests || (int)response.StatusCode>=500)
            {
                var retry=response.Headers.RetryAfter;
                var wait=retry?.Delta ?? (retry?.Date-DateTimeOffset.UtcNow) ?? TimeSpan.Zero;
                var floor=TimeSpan.FromSeconds(response.StatusCode==HttpStatusCode.TooManyRequests?60:5);
                cooldown=DateTimeOffset.UtcNow+(wait>floor?wait:floor);
            }
            response.EnsureSuccessStatusCode();
            var text=await response.Content.ReadAsStringAsync(ct);
            var node=JsonNode.Parse(text)??throw new InvalidDataException();
            failures=0;
            if(cacheable) Cache.Set(path,text,new MemoryCacheEntryOptions()
                .SetSize(text.Length*2L).SetAbsoluteExpiration(TimeSpan.FromSeconds(60)));
            return node;
        }
        catch(Exception ex) when(!ct.IsCancellationRequested && ex is HttpRequestException or TaskCanceledException)
        {
            if(ex is not HttpRequestException { StatusCode: not null } && cooldown<=DateTimeOffset.UtcNow && ++failures>=3)
                cooldown=DateTimeOffset.UtcNow.AddSeconds(30);
            throw;
        }
        finally{Gate.Release();}
    }
}
