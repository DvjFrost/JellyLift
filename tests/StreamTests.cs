using System.Text.Json.Nodes;

namespace Lift;

internal static class Source
{
    internal static int Calls;
    internal static readonly List<string> Order=[];
    private sealed class Handler:HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage req,CancellationToken ct)
        {
            if(req.RequestUri!.AbsolutePath.StartsWith("/priority/"))
            {
                Order.Add(req.RequestUri.AbsolutePath);
                return Task.FromResult(new HttpResponseMessage{Content=new StringContent("{}")});
            }
            Calls++;
            return Task.FromResult(new HttpResponseMessage(Calls>1?System.Net.HttpStatusCode.TooManyRequests:System.Net.HttpStatusCode.OK)
                {Content=new StringContent("{}")});
        }
    }
    internal static readonly HttpClient Http=new(new Handler());
}

internal static class StreamTests
{
    internal static async Task Run()
    {
        var seasons=JsonNode.Parse("""[{"season":2,"episodes":[{"episode":1}]},{"season":1,"episodes":[{"episode_label":"4-5"},{"episode":2},{"episode":1}]}]""")!.AsArray();
        if(EpisodeOrder.Following(seasons,1,"2")!=(1,"4-5")||EpisodeOrder.Following(seasons,1,"4-5")!=(2,"1")||
           EpisodeOrder.Following(seasons,2,"1")!=null)throw new Exception("episode order");
        Console.WriteLine("PASS next episode, combined episodes and next season");
        await LiftRequests.Read("priority/start",null,default);
        var background=LiftRequests.Read("priority/background",null,default);
        var player=LiftRequests.Read("priority/player",null,default,true);
        await Task.WhenAll(background,player);
        if(!Source.Order.SequenceEqual(new[]{"/priority/start","/priority/player","/priority/background"}))
            throw new Exception("playback priority");
        Console.WriteLine("PASS playback priority while catalog waits");
        var watch=System.Diagnostics.Stopwatch.StartNew();
        await Task.WhenAll(Enumerable.Range(0,12).Select(_=>LiftRequests.Read("playlist?id=1",null,default)));
        if(Source.Calls!=1)throw new Exception("duplicate API calls");
        foreach(var id in new[]{2,3})
        {
            try{await LiftRequests.Read("playlist?id="+id,null,default);throw new Exception("cooldown");}
            catch(HttpRequestException ex)when((int?)ex.StatusCode==429){}
        }
        if(Source.Calls!=2||watch.ElapsedMilliseconds<700)throw new Exception("rate limit");
        Console.WriteLine("PASS API spacing, concurrent duplicate suppression, 429 cooldown");
        var url=new Uri("https://cdn.infronix.ws/path/index");
        var hls=LiftStreams.Parse("#EXTM3U\n#EXT-X-MEDIA:TYPE=AUDIO,URI=\"ru/index\"\n#EXT-X-STREAM-INF:CODECS=\"avc1\",RESOLUTION=1280x720\n720/main",url,"h264",new JsonArray("Fox"));
        if(hls.Audio.Single().Name!="Fox"||hls.Video.Single().Height!=720)throw new Exception("HLS");
        var dash=LiftStreams.Parse("""
        <MPD type="static"><Period><AdaptationSet contentType="video"><Representation height="1080" id="2">
        <SegmentTemplate initialization="init" media="$RepresentationID$/$Number$"><SegmentTimeline><S d="10" r="2"/></SegmentTimeline></SegmentTemplate>
        </Representation></AdaptationSet></Period></MPD>
        """,url,"av1",null);
        if(dash.Video.Single().Parts.Last().AbsolutePath!="/path/2/3")throw new Exception("MPD");
        foreach(var line in new[]{"http://127.0.0.1/a","https://cdn.infronix.ws.example.org/","file:///a","#EXT-X-KEY:URI=\"foo\""})
        {
            try{LiftStreams.Segments(line+"\n1.ts\n#EXT-X-ENDLIST",url);throw new Exception("untrusted segment");}
            catch(InvalidDataException){}
        }
        Console.WriteLine("PASS HLS audio, DASH timeline, rejected external hosts and encrypted streams");
        if(Environment.GetEnvironmentVariable("LIFT_AV1_TEST")=="1")
            await StreamMux.Remux(".lab/jellyfin/ffmpeg.exe",".lab/av1-test.webm",null,
                ".lab/av1-test.mkv","Test",false,default);
        if(Environment.GetEnvironmentVariable("LIFT_SAMPLE_TEST")!="1")return;
        using var client=new HttpClient(new HttpClientHandler{AllowAutoRedirect=false});
        foreach(var codec in new[]{"h264","vp9"})
        {
            var mp4=codec=="h264";
            var parsed=LiftStreams.Parse(File.ReadAllText(".lab/sample-"+(mp4?"hls":"dash_vp9")+".txt"),url,codec,null);
            var prefix=".lab/check-"+Guid.NewGuid().ToString("N");
            async Task Fetch(LiftTrack track,string name)
            {
                var parts=track.Parts;
                if(mp4)parts=LiftStreams.Segments(await client.GetStringAsync(parts[0]),parts[0]);
                using var output=File.Create(prefix+name);
                foreach(var u in parts.Take(mp4?1:3))
                {
                    await Task.Delay(600);
                    output.Write(await client.GetByteArrayAsync(u));
                }
            }
            await Fetch(parsed.Video.MinBy(x=>x.Height)!,".video");
            await Fetch(parsed.Audio.First(),".audio");
            await StreamMux.Remux(".lab/jellyfin/ffmpeg.exe",prefix+".video",prefix+".audio",prefix+".part","Test",mp4,default);
            Console.WriteLine("SAMPLE "+prefix+".part");
        }
    }
}
