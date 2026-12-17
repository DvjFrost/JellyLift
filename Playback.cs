using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Authorization;
using System.Net;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using Microsoft.Extensions.Caching.Memory;

namespace Lift;

[ApiController, AllowAnonymous, Route("Lift")]
public sealed class PlaybackController : ControllerBase
{
    internal static readonly MemoryCache Manifests = new(new MemoryCacheOptions { SizeLimit = 256 });
    internal sealed record Master(string Text,Uri Url,JsonArray? Names);
    internal static bool ForDevice(string path,int height,out string? playlist)
    {
        playlist=null;
        if(!Manifests.TryGetValue(path,out Master? raw)||raw==null)return false;
        playlist=Hls(raw.Text,raw.Url,height,raw.Names);
        return playlist!=null;
    }
    [HttpGet("direct/{ticket:guid}/master.m3u8")]
    public IActionResult Direct(Guid ticket)
    {
        if (!Manifests.TryGetValue(ticket, out string? data) || data==null) return NotFound();
        Response.Headers.CacheControl="private, no-store";
        return Content(data,"application/vnd.apple.mpegurl");
    }

    [HttpGet("{id:int}/{season:int}/{episode}/play")]
    public async Task<IActionResult> Play(int id, int season, string episode, CancellationToken ct)
    {
        var ip = HttpContext.Connection.RemoteIpAddress;
        if (ip is null || !IPAddress.IsLoopback(ip) || Request.Headers.ContainsKey("X-Forwarded-For")) return Forbid();
        if (id<=0 || season<0 || !Regex.IsMatch(episode,@"^[0-9]+(-[0-9]+)?$")) return NotFound();
        try
        {
            var prepared=await Prepare(id,season,episode,ct);
            if(prepared==null)return NotFound("Нет подходящего потока для выбранного кодека и разрешения");
            Response.Headers.CacheControl="no-store";
            return Content(prepared.Text,prepared.Type);
        }
        catch (HttpRequestException ex)
        {
            return ex.StatusCode==HttpStatusCode.NotFound ? NotFound() : StatusCode(502,"Источник Lift временно недоступен");
        }
        catch (TaskCanceledException) when (!ct.IsCancellationRequested)
        {
            return StatusCode(504,"Источник Lift не ответил вовремя");
        }
    }

    internal record Prepared(string Text,string Type);
    private static readonly MemoryCache Ready=new(new MemoryCacheOptions{SizeLimit=32*1024*1024});
    private static readonly SemaphoreSlim[] Locks=Enumerable.Range(0,128).Select(_=>new SemaphoreSlim(1,1)).ToArray();
    internal static async Task<Prepared?> Prepare(int id,int season,string episode,CancellationToken ct,bool background=false)
    {
        var c=Plugin.Current.Configuration;
        string path=$"/Lift/{id}/{season}/{episode}/play";
        var key=(path,c.Codec,c.Height);
        if(Ready.TryGetValue(key,out Prepared? hit))return hit;
        var gate=Locks[(path.GetHashCode()&int.MaxValue)%Locks.Length];
        await gate.WaitAsync(ct);
        try
        {
            if(Ready.TryGetValue(key,out hit))return hit;
            var result=await Resolve(id,season,episode,path,c,ct,background);
            if(result!=null)Ready.Set(key,result,new MemoryCacheEntryOptions()
                .SetSize(result.Text.Length*2L).SetAbsoluteExpiration(TimeSpan.FromSeconds(55)));
            return result;
        }
        finally{gate.Release();}
    }

    private static async Task<Prepared?> Resolve(int id,int season,string episode,string path,Settings c,CancellationToken ct,bool background)
    {
        var media=await LiftRequests.Read($"playlist?id={id}",null,ct,!background);
        if (season != 0 || media["seasons"] is JsonArray)
        {
            media = media["seasons"]?.AsArray().FirstOrDefault(s=>s!["season"]!.ToString()==season.ToString())?
                ["episodes"]?.AsArray().FirstOrDefault(e=>e?["episode_label"]?.ToString()==episode ||
                    e?["episode"]?.ToString()==episode);
            if (media is null) return null;
        }
        var codecs = c.Codec=="auto" ? new[]{"h264","vp9","av1"} : new[]{c.Codec};
        foreach (var codec in codecs)
        {
            bool hls = codec=="h264";
            if (media["streams"]?[hls ? "hls" : "dash_"+codec] is not JsonNode value) continue;
            var url = new Uri(value.ToString());
            if(url.Scheme!="https" || !url.Host.EndsWith(".infronix.ws")) continue;
            string data = await Source.Http.GetStringAsync(url,ct);
            string? result = hls ? Hls(data,url,c.Height,media["audio"]?["names"] as JsonArray) : Dash(data,url,c.Height);
            if (result!=null)
            {
                TrackLabels.Remember(path,media,hls);
                if(hls) Manifests.Set(path,new Master(data,url,media["audio"]?["names"] as JsonArray),new MemoryCacheEntryOptions()
                    .SetSize(1).SetAbsoluteExpiration(TimeSpan.FromMinutes(2)));
                return new Prepared(result,hls ? "application/vnd.apple.mpegurl" : "application/dash+xml");
            }
        }
        return null;
    }

    internal static string? Hls(string data, Uri url, int cap, JsonArray? names)
    {
        var lines = data.Replace("\r","").Split('\n');
        var output = new List<string>();
        int count=0, audio=0;
        for(int i=0;i<lines.Length;i++)
        {
            string line=lines[i];
            if(line.StartsWith("#EXT-X-STREAM-INF:"))
            {
                string path=lines[++i];
                var height=Regex.Match(line,@"RESOLUTION=\d+x(\d+)");
                if(!height.Success || int.Parse(height.Groups[1].Value)>cap || !line.Contains("avc1")) continue;
                output.Add(line);
                output.Add(new Uri(url,path).AbsoluteUri);
                count++;
                continue;
            }
            if(line.StartsWith("#EXT-X-I-FRAME")) continue;
            if(line.Contains("TYPE=AUDIO"))
            {
                if(names!=null && audio<names.Count)
                {
                    string title=Regex.Replace(names[audio]!.ToString(),"[\"\\r\\n]"," ");
                    line=Regex.Replace(line,"NAME=\"[^\"]*\"",m=>$"NAME=\"{audio+1}. {title}\"");
                }
                audio++;
            }
            output.Add(Regex.Replace(line,"URI=\"([^\"]+)\"",m=>"URI=\""+new Uri(url,m.Groups[1].Value).AbsoluteUri+"\""));
        }
        return count>0 ? string.Join("\n",output) : null;
    }

    internal static string? Dash(string data,Uri url,int cap)
    {
        var doc=XDocument.Parse(data);
        var root=doc.Root!;
        var ns=root.Name.Namespace;
        var baseUrl=root.Element(ns+"BaseURL");
        if(baseUrl==null) root.AddFirst(new XElement(ns+"BaseURL",new Uri(url,".").AbsoluteUri));
        else baseUrl.Value=new Uri(url,baseUrl.Value).AbsoluteUri;
        int count=0;
        foreach(var rep in root.Descendants(ns+"Representation").ToList())
        {
            if((int?)rep.Attribute("height") is not int h) continue;
            if(h>cap) rep.Remove(); else count++;
        }
        foreach(var set in root.Descendants(ns+"AdaptationSet").Where(x=>!x.Elements(ns+"Representation").Any()).ToList()) set.Remove();
        return count>0 ? doc.ToString() : null;
    }
}
