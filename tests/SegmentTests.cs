using System.Net;

namespace Lift;

internal sealed class SegmentTests:HttpMessageHandler
{
    private int calls;
    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request,CancellationToken token)
    {
        var result=new HttpResponseMessage(++calls==2?HttpStatusCode.TooManyRequests:HttpStatusCode.OK)
        {
            Content=new ByteArrayContent(calls==1?[8,9]:[2,3,4])
        };
        if(calls==1)result.Content.Headers.ContentLength=3;
        if(calls==2)result.Headers.RetryAfter=new(TimeSpan.FromSeconds(90));
        return Task.FromResult(result);
    }
    internal static async Task Run()
    {
        using var target=new MemoryStream();
        target.WriteByte(1);
        using var client=new HttpClient(new SegmentTests());
        List<double> delays=[];
        await SegmentReader.Read(client,new Uri("https://example.invalid/"),target,default,
            (_,_,delay)=>delays.Add(delay.TotalSeconds),(_,_)=>Task.CompletedTask);
        if(!target.ToArray().SequenceEqual(new byte[]{1,2,3,4})||!delays.SequenceEqual(new double[]{4,90}))
            throw new Exception("partial write or Retry-After");
        Console.WriteLine("PASS segment rollback, network retry and Retry-After");
    }
}
