using System.Text.Json;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Lift;

internal sealed record Totals(long Api=0,long Cdn=0,long ApiHits=0,long Cards=0,long Errors=0,long Limited=0,long Bytes=0)
{
    public static Totals operator +(Totals a,Totals b)=>new(a.Api+b.Api,a.Cdn+b.Cdn,a.ApiHits+b.ApiHits,
        a.Cards+b.Cards,a.Errors+b.Errors,a.Limited+b.Limited,a.Bytes+b.Bytes);
}

internal sealed class Traffic
{
    internal static readonly Traffic Current=new();
    private readonly Dictionary<long,Totals> minutes=new();
    private bool dirty;
    internal void Add(Totals delta,DateTimeOffset? at=null)
    {
        var key=(at??DateTimeOffset.UtcNow).ToUnixTimeSeconds()/60;
        lock(minutes)
        {
            minutes[key]=(minutes.GetValueOrDefault(key)??new Totals())+delta;
            dirty=true;
        }
    }
    internal (Totals Today,Totals Day) Report(DateTimeOffset now)
    {
        var today=new Totals();
        var day=new Totals();
        long start=new DateTimeOffset(now.LocalDateTime.Date).ToUnixTimeSeconds()/60;
        long end=now.ToUnixTimeSeconds()/60;
        lock(minutes)
        foreach(var (minute,value) in minutes)
        {
            if(minute>end)continue;
            if(minute>=start)today+=value;
            if(minute>end-1440)day+=value;
        }
        return (today,day);
    }
    internal void Load(string path)
    {
        if(!File.Exists(path))return;
        var rows=JsonSerializer.Deserialize<Dictionary<long,Totals>>(File.ReadAllBytes(path));
        if(rows==null)return;
        lock(minutes)
        foreach(var (k,v) in rows)
            if(v!=null)minutes[k]=(minutes.GetValueOrDefault(k)??new Totals())+v;
    }
    internal void Save(string path)
    {
        byte[] data;
        lock(minutes)
        {
            if(!dirty)return;
            long oldest=DateTimeOffset.UtcNow.ToUnixTimeSeconds()/60-1560;
            foreach(var k in minutes.Keys.Where(k=>k<oldest).ToArray())minutes.Remove(k);
            data=JsonSerializer.SerializeToUtf8Bytes(minutes);
            dirty=false;
        }
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllBytes(path+".tmp",data);
            File.Move(path+".tmp",path,true);
        }
        catch{lock(minutes)dirty=true;throw;}
    }
}

internal sealed class TrafficWriter(ILogger<TrafficWriter> log):BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken ct)
    {
        var path=Path.Combine(Plugin.Current.Configuration.Root,"traffic.json");
        void Run(Action<string> action)
        {
            try{action(path);}
            catch(Exception e){log.LogWarning("Lift traffic statistics unavailable ({Error})",e.GetType().Name);}
        }
        Run(Traffic.Current.Load);
        using var timer=new PeriodicTimer(TimeSpan.FromMinutes(1));
        try{while(await timer.WaitForNextTickAsync(ct))Run(Traffic.Current.Save);}
        finally{Run(Traffic.Current.Save);}
    }
}

internal sealed class TrafficHandler(HttpMessageHandler inner,Traffic meter):DelegatingHandler(inner)
{
    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request,CancellationToken ct)
    {
        var host=request.RequestUri!.Host;
        if(host=="image.tmdb.org")return await base.SendAsync(request,ct);
        meter.Add(host=="api.llff.ws"?new(Api:1):new(Cdn:1));
        try
        {
            var response=await base.SendAsync(request,ct);
            if(!response.IsSuccessStatusCode)
                meter.Add(new(Errors:1,Limited:(int)response.StatusCode==429?1:0));
            response.Content=new Measured(response.Content,meter,response.IsSuccessStatusCode);
            return response;
        }
        catch{if(!ct.IsCancellationRequested)meter.Add(new(Errors:1));throw;}
    }

    private sealed class Measured:HttpContent
    {
        private readonly HttpContent body;
        private readonly Traffic meter;
        private readonly bool success;
        internal Measured(HttpContent content,Traffic traffic,bool ok)
        {
            body=content;meter=traffic;success=ok;
            foreach(var h in body.Headers)Headers.TryAddWithoutValidation(h.Key,h.Value);
        }
        protected override bool TryComputeLength(out long length)
        {
            length=body.Headers.ContentLength??-1;
            return length>=0;
        }
        protected override Task SerializeToStreamAsync(Stream target,System.Net.TransportContext? context)
            =>SerializeToStreamAsync(target,context,CancellationToken.None);
        protected override async Task SerializeToStreamAsync(Stream target,System.Net.TransportContext? context,CancellationToken ct)
        {
            var buffer=System.Buffers.ArrayPool<byte>.Shared.Rent(65536);
            long bytes=0;
            try
            {
                var input=await body.ReadAsStreamAsync(ct);
                int n;
                while((n=await input.ReadAsync(buffer.AsMemory(),ct))>0)
                {
                    bytes+=n;
                    await target.WriteAsync(buffer.AsMemory(0,n),ct);
                }
            }
            catch{if(success&&!ct.IsCancellationRequested)meter.Add(new(Errors:1));throw;}
            finally
            {
                System.Buffers.ArrayPool<byte>.Shared.Return(buffer);
                meter.Add(new(Bytes:bytes));
            }
        }
        protected override void Dispose(bool disposing){if(disposing)body.Dispose();base.Dispose(disposing);}
    }
}
