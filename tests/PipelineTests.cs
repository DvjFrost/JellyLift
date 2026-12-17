using System.Diagnostics;
using System.Security.Cryptography;

namespace Lift;
internal sealed class PipelineTests:HttpMessageHandler
{
    int active,peak;
    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage req,CancellationToken ct)
    {
        var id=int.Parse(req.RequestUri!.AbsolutePath[1..]);
        var n=Interlocked.Increment(ref active);
        lock(this)peak=Math.Max(n,peak);
        try
        {
            await Task.Delay(id==1?100:5,ct);
            return new HttpResponseMessage{Content=new ByteArrayContent([(byte)id])};
        }
        finally{Interlocked.Decrement(ref active);}
    }

    internal static async Task Run()
    {
        var dir=Directory.CreateDirectory(".lab/tests/"+Guid.NewGuid()).FullName;
        var handler=new PipelineTests();
        using var fake=new HttpClient(handler);
        var parts=Enumerable.Range(1,24).Select(i=>new Uri("https://example.invalid/"+i)).ToArray();
        string v=Path.Combine(dir,"video"),a=Path.Combine(dir,"audio");
        await SegmentPipeline.Run(fake,"max",parts[..16],parts[16..],v,a,_=>{},(_,_,_,_)=>{},default);
        if(handler.peak!=6||!File.ReadAllBytes(v).Concat(File.ReadAllBytes(a)).SequenceEqual(Enumerable.Range(1,24).Select(i=>(byte)i))
            ||Directory.GetFiles(dir).Length!=2)throw new Exception("segment order");
        using var cancel=new CancellationTokenSource();
        try
        {
            await SegmentPipeline.Run(fake,"max",parts,[],v+"2",a+"2",_=>cancel.Cancel(),(_,_,_,_)=>{},cancel.Token);
            throw new Exception("cancellation");
        }
        catch(OperationCanceledException){}
        if(Directory.GetFiles(dir).Length!=3)throw new Exception("temporary segment leak");
        Console.WriteLine("PASS parallelism, ordered tracks, cancellation and temporary file cleanup");
        if(Environment.GetEnvironmentVariable("LIFT_PIPELINE_BENCH")!="1")return;
        using var client=new HttpClient(new HttpClientHandler{AllowAutoRedirect=false});
        var master=await client.GetStringAsync("http://127.0.0.1:18096/Lift/383/0/0/play");
        var streams=LiftStreams.Parse(master,new Uri("https://example.invalid/"),"h264",null);
        async Task<Uri[]> First(LiftTrack t)
        {
            var url=t.Parts.Single();
            return LiftStreams.Segments(await client.GetStringAsync(url),url).Take(4).ToArray();
        }
        var video=await First(streams.Video.MinBy(x=>x.Height)!);
        var audio=await First(streams.Audio.First());
        string? reference=null;
        foreach(var mode in new[]{"baseline","standard","fast","max","eco"})
        {
            var timer=Stopwatch.StartNew();
            if(mode=="baseline")
            {
                foreach(var (urls,path) in new[]{(video,v+mode),(audio,a+mode)})
                {
                    await using var target=File.Create(path);
                    foreach(var url in urls)
                    {
                        await Task.Delay(500);
                        await SegmentReader.Read(client,url,target,default,(_,_,_)=>{});
                    }
                }
            }
            else await SegmentPipeline.Run(client,mode,video,audio,v+mode,a+mode,_=>{},(_,_,_,_)=>{},default);
            timer.Stop();
            string Hash(string path)=>Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(path+mode)));
            var hash=Hash(v)+Hash(a);
            reference??=hash;
            if(hash!=reference)throw new Exception("hash mismatch");
            Console.WriteLine($"{mode} {timer.ElapsedMilliseconds} ms {new FileInfo(v+mode).Length+new FileInfo(a+mode).Length} bytes SHA256 OK");
            await Task.Delay(1000);
        }
    }
}
