using System.Net;

namespace Lift;

internal static class SegmentReader
{
    internal static async Task Read(HttpClient client,Uri url,Stream target,CancellationToken ct,
        Action<int,string,TimeSpan> retry,Func<TimeSpan,CancellationToken,Task>? pause=null,
        Func<CancellationToken,Task>? permit=null)
    {
        pause??=Task.Delay;
        var offset=target.Position;
        for(int attempt=1;;attempt++)
        {
            TimeSpan? requested=null;
            try
            {
                if(permit!=null)await permit(ct);
                using var timeout=CancellationTokenSource.CreateLinkedTokenSource(ct);
                timeout.CancelAfter(TimeSpan.FromMinutes(2));
                using var response=await client.GetAsync(url,HttpCompletionOption.ResponseHeadersRead,timeout.Token);
                var after=response.Headers.RetryAfter;
                requested=after?.Delta??after?.Date-DateTimeOffset.UtcNow;
                response.EnsureSuccessStatusCode();
                await response.Content.CopyToAsync(target,timeout.Token);
                var written=target.Position-offset;
                if(written<=0||response.Content.Headers.ContentLength is long size&&written!=size)
                    throw new HttpRequestException("Segment truncated");
                return;
            }
            catch(Exception ex)when(!ct.IsCancellationRequested && ex is HttpRequestException or OperationCanceledException or HttpIOException)
            {
                var code=(int?)((ex as HttpRequestException)?.StatusCode);
                if(attempt>=4||code is >=400 and <500 and not (408 or 429))throw;
                var delay=TimeSpan.FromSeconds(code==429?60:2<<attempt);
                if(requested>delay)delay=requested.Value;
                target.SetLength(offset);
                target.Position=offset;
                retry(attempt,code?.ToString()??ex.GetType().Name,delay);
                await pause(delay,ct);
            }
        }
    }
}
