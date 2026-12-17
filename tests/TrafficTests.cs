namespace Lift;
internal sealed class TrafficTests:HttpMessageHandler
{
    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request,CancellationToken ct)
        =>Task.FromResult(new HttpResponseMessage(request.RequestUri!.AbsolutePath=="/limit"?
            System.Net.HttpStatusCode.TooManyRequests:System.Net.HttpStatusCode.OK){Content=new StringContent("abc")});
    internal static async Task Run()
    {
        var meter=new Traffic();
        using var client=new HttpClient(new TrafficHandler(new TrafficTests(),meter));
        if(await client.GetStringAsync("https://api.llff.ws/test")!="abc")throw new Exception("body");
        using var response=await client.GetAsync("https://example.invalid/limit",HttpCompletionOption.ResponseHeadersRead);
        await response.Content.CopyToAsync(Stream.Null);
        await client.GetStringAsync("https://image.tmdb.org/test");
        var now=DateTimeOffset.Now;
        meter.Add(new(Api:9),now.AddHours(-25));
        var path=Path.Combine(Plugin.Current.Configuration.Root,"traffic.json");
        meter.Save(path);
        var copy=new Traffic();
        copy.Load(path);
        if(copy.Report(now).Day!=new Totals(Api:1,Cdn:1,Limited:1,Errors:1,Bytes:6))throw new Exception("traffic totals");
        var clock=new Traffic();
        var morning=new DateTimeOffset(DateTime.Today.AddHours(8));
        clock.Add(new(Cards:1),morning.AddHours(-12));
        if(clock.Report(morning).Today.Cards!=0||clock.Report(morning).Day.Cards!=1)throw new Exception("traffic date");
        Console.WriteLine("PASS traffic, streamed bytes, rate limits, persistence and midnight");
    }
}
