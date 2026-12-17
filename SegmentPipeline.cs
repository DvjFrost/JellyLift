namespace Lift;

internal static class SegmentPipeline
{
    internal static (int Width,int Interval) Profile(string? mode)=>mode switch
    {
        "eco"=>(1,500),"fast"=>(4,50),"max"=>(6,0),_=>(2,150)
    };

    internal static async Task Run(HttpClient http,string mode,Uri[] video,Uri[] audio,
        string videoPath,string audioPath,Action<int> progress,Action<int,int,string,TimeSpan> retry,
        CancellationToken ct,Func<long?>? available=null)
    {
        var (width,interval)=Profile(mode);
        using var stop=CancellationTokenSource.CreateLinkedTokenSource(ct);
        var token=stop.Token;
        var gate=new object();
        var next=DateTimeOffset.MinValue;
        int limit=width,stable=0;
        async Task Permit(CancellationToken cancel)
        {
            while(true)
            {
                TimeSpan delay;
                lock(gate)
                {
                    var now=DateTimeOffset.UtcNow;
                    delay=next-now;
                    if(delay<=TimeSpan.Zero)
                    {
                        next=now.AddMilliseconds(limit==width?interval:Math.Max(500,interval));
                        return;
                    }
                }
                await Task.Delay(delay,cancel);
            }
        }
        async Task<FileStream> Fetch(Uri url,int number)
        {
            var tmp=new FileStream(videoPath+"."+number,FileMode.CreateNew,FileAccess.ReadWrite,FileShare.None,
                65536,FileOptions.Asynchronous|FileOptions.DeleteOnClose);
            try
            {
                await SegmentReader.Read(http,url,tmp,token,(attempt,reason,delay)=>{
                    lock(gate)
                    {
                        stable=0;
                        limit=1;
                        var resume=DateTimeOffset.UtcNow+delay;
                        if(resume>next)next=resume;
                        retry(number,attempt,reason,delay);
                    }
                },permit:Permit);
                tmp.Position=0;
                return tmp;
            }
            catch{await tmp.DisposeAsync();throw;}
        }

        await using var v=new FileStream(videoPath,FileMode.CreateNew,FileAccess.Write,FileShare.None,131072,true);
        await using var a=audio.Length>0?new FileStream(audioPath,FileMode.CreateNew,FileAccess.Write,FileShare.None,131072,true):null;
        // Keep a bounded window. Only the ordered consumer writes the final tracks.
        var pending=new Queue<(Task<FileStream> Part,FileStream Output)>();
        int vi=0,ai=0,done=0,total=video.Length+audio.Length;
        try
        {
            while(done<total)
            {
                token.ThrowIfCancellationRequested();
                if(done%16==0&&available?.Invoke() is long free && free<v.Position+(a?.Position??0)+1073741824L)
                    throw new IOException("Insufficient free space");
                while(vi+ai<total&&pending.Count<Volatile.Read(ref limit))
                {
                    var useVideo=ai==audio.Length||vi<video.Length&&(long)vi*audio.Length<=(long)ai*video.Length;
                    var url=useVideo?video[vi++]:audio[ai++];
                    pending.Enqueue((Fetch(url,vi+ai),useVideo?v:a!));
                }
                var (part,output)=pending.Dequeue();
                await using var input=await part;
                await input.CopyToAsync(output,token);
                progress(++done*95/total);
                lock(gate)
                {
                    if(limit<width&&++stable>=16){stable=0;limit++;}
                }
            }
        }
        finally
        {
            stop.Cancel();
            foreach(var (part,_) in pending)
            {
                try{await (await part).DisposeAsync();}
                catch(Exception)when(part.IsCanceled||part.IsFaulted){}
            }
        }
    }
}
