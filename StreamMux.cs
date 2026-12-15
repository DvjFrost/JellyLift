using System.Diagnostics;

namespace Lift;

internal static class StreamMux
{
    internal static async Task Remux(string ffmpeg,string video,string? audio,string output,string voice,bool mp4,CancellationToken ct)
    {
        var start=new ProcessStartInfo(ffmpeg){UseShellExecute=false,CreateNoWindow=true,RedirectStandardError=true};
        void Args(params string[] args){foreach(var arg in args)start.ArgumentList.Add(arg);}
        Args("-nostdin","-v","error","-xerror","-n","-protocol_whitelist","file","-format_whitelist","mpegts,matroska,webm,mov,aac","-i",video);
        if(audio!=null)Args("-protocol_whitelist","file","-format_whitelist","mpegts,matroska,webm,mov,aac","-i",audio);
        Args("-map","0:v:0","-map",audio==null?"0:a:0":"1:a:0","-c","copy","-metadata:s:a:0","title="+voice);
        if(mp4)Args("-bsf:a","aac_adtstoasc","-movflags","+faststart","-f","mp4");
        else Args("-f","matroska");
        Args(output);
        using var process=Process.Start(start)??throw new InvalidOperationException();
        var drain=process.StandardError.BaseStream.CopyToAsync(Stream.Null);
        using var cancel=ct.Register(()=>{try{process.Kill(true);}catch(InvalidOperationException){}});
        await process.WaitForExitAsync();
        await drain;
        ct.ThrowIfCancellationRequested();
        if(process.ExitCode!=0||new FileInfo(output).Length==0)throw new InvalidOperationException();
    }
}
