using MediaBrowser.Model.Session;
using MediaBrowser.Model.Dto;
using MediaBrowser.Model.Entities;
using MediaBrowser.Model.MediaInfo;
using Microsoft.AspNetCore.Mvc.Filters;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.AspNetCore.Http;

namespace Lift;

internal sealed class VoiceFilter:IAsyncActionFilter
{
    private static readonly object Explicit=new(),ItemKey=new(),DisableDirect=new();
    private static readonly MemoryCache Attempts=new(new MemoryCacheOptions{SizeLimit=1024});
    private static object Attempt(HttpContext http,Guid item)=>(http.User.GetUserId(),http.User.GetDeviceId(),item);
    internal static bool UseServer(HttpContext http,MediaSourceInfo source,bool android)
    {
        if(http.Items.ContainsKey(DisableDirect))return true;
        if(!android||http.Items[ItemKey] is not Guid item||!source.SupportsTranscoding||string.IsNullOrEmpty(source.TranscodingUrl))return false;
        if(!Attempts.TryGetValue(Attempt(http,item),out int previous))return false;
        return previous<0||source.DefaultAudioStreamIndex==null||previous==source.DefaultAudioStreamIndex;
    }
    private static void Observe(HttpContext http,PlaybackProgressInfo info)
    {
        var key=Attempt(http,info.ItemId);
        if(info is PlaybackStartInfo)
        {
            Attempts.Set(key,info.AudioStreamIndex??-1,new MemoryCacheEntryOptions().SetSize(1).SetAbsoluteExpiration(TimeSpan.FromSeconds(20)));
        }
        else if(info.PositionTicks>TimeSpan.FromSeconds(2).Ticks)Attempts.Remove(key);
    }
    private static readonly MemoryCache Sessions=new(new MemoryCacheOptions{SizeLimit=2048});
    private sealed class State(int series,Dictionary<int,string> titles,int? selected,int? requested)
    {
        public readonly int Series=series;
        public readonly Dictionary<int,string> Names=titles;
        public int? Last=selected;
        public bool FromHls;
        public int? Requested=requested;
    }
    private static string? Voice(HttpContext http,int series,string? value=null)
    {
        var cfg=Plugin.Current.Configuration;
        if(!cfg.RememberVoice||series<=0)return null;
        try{return Preferences.Voice(cfg.Root,http.User.GetUserId(),series,value);}
        catch(Exception e)when(e is Microsoft.Data.Sqlite.SqliteException or IOException or UnauthorizedAccessException)
        {
            http.RequestServices.GetRequiredService<ILogger<VoiceFilter>>().LogWarning("Lift voice storage {Reason}",e.GetType().Name);
            return null;
        }
    }
    private static State? Lookup(HttpContext http,Guid item,string? session)
    {
        var user=http.User.GetUserId();
        var key=(user,http.User.GetDeviceId(),item);
        if(!string.IsNullOrEmpty(session)&&Sessions.TryGetValue((user,item,session),out State? exact))return exact;
        return Sessions.TryGetValue((key,""),out State? latest)?latest:null;
    }

    private static void Confirm(HttpContext http,State? state,int? reported,string via)
    {
        if(state==null||!Plugin.Current.Configuration.RememberVoice)return;
        lock(state)
        {
            if(via=="HLS")state.FromHls=true;
            // A remux contains a single audio track. Its local index can be zero for every voice.
            if(via=="player"&&state.FromHls)return;
            int? track=reported;
            if(!track.HasValue||!state.Names.ContainsKey(track.Value))track=state.Requested;
            if(track is not int index||!state.Names.TryGetValue(index,out var name)||string.IsNullOrWhiteSpace(name))return;
            if(state.Last==index&&state.Requested!=index)return;
            if(state.Names.Values.Count(n=>Preferences.Key(n)==Preferences.Key(name))!=1)return;
            if(Voice(http,state.Series,name)==null)return;
            state.Last=index;
            state.Requested=null;
            http.RequestServices.GetRequiredService<ILogger<VoiceFilter>>().LogInformation(
                "Lift saved voice for series {Series}, index {Index}, via {Via}",state.Series,index,via);
        }
    }

    public async Task OnActionExecutionAsync(ActionExecutingContext context,ActionExecutionDelegate next)
    {
        var http=context.HttpContext;
        if(http.User.Identity?.IsAuthenticated!=true){await next();return;}
        var args=context.ActionArguments;
        if(args.TryGetValue("itemId",out var raw)&&raw is Guid itemId)
        {
            http.Items[ItemKey]=itemId;
            // The host binds the body. Avoid a static reference to its private DTO.
            var dto=args.Values.FirstOrDefault(x=>x?.GetType().Name=="PlaybackInfoDto");
            if((args.TryGetValue("enableDirectPlay",out var direct)&&direct is false)||dto?.GetType().GetProperty("EnableDirectPlay")?.GetValue(dto) is false)
                http.Items[DisableDirect]=true;
            int? explicitIndex=args.TryGetValue("audioStreamIndex",out var idx)?idx as int?:null;
            explicitIndex??=dto?.GetType().GetProperty("AudioStreamIndex")?.GetValue(dto) as int?;
            if(explicitIndex>=0)http.Items[Explicit]=explicitIndex;
        }
        var info=args.Values.OfType<PlaybackProgressInfo>().FirstOrDefault();
        var result=await next();
        if(result.Exception!=null||http.Response.StatusCode>=400||result.Result is Microsoft.AspNetCore.Mvc.Infrastructure.IStatusCodeActionResult {StatusCode:>=400})return;
        if(info!=null)
        {
            Observe(http,info);
            NextEpisode.Progress(info.ItemId,info.PositionTicks);
            Confirm(http,Lookup(http,info.ItemId,info.PlaySessionId),info.AudioStreamIndex,"player");
        }
        var request=http.Request;
        if(HttpMethods.IsGet(request.Method)&&request.Path.Value?.EndsWith("/master.m3u8",StringComparison.OrdinalIgnoreCase)==true
            &&int.TryParse(request.Query["AudioStreamIndex"],out int selected)&&selected>=0)
        {
            var parts=request.Path.Value.Split('/',StringSplitOptions.RemoveEmptyEntries);
            if(parts.Length>=3&&Guid.TryParse(parts[^2],out var video))
                Confirm(http,Lookup(http,video,request.Query["PlaySessionId"]),selected,"HLS");
        }
    }

    internal static void Apply(HttpContext http,MediaSourceInfo source,Uri uri,string[] names,PlaybackInfoResponse? playback)
    {
        if(playback!=null&&http.Items[ItemKey] is Guid playing)
            NextEpisode.Register(playing,uri.AbsolutePath,source.RunTimeTicks);
        var tracks=source.MediaStreams.Where(x=>x.Type==MediaStreamType.Audio).OrderBy(x=>x.Index).ToArray();
        if(names.Length==0||names.Length!=tracks.Length||http.User.Identity?.IsAuthenticated!=true)return;
        var parts=uri.AbsolutePath.Split('/');
        if(parts.Length!=6||!int.TryParse(parts[2],out int id))return;
        int series=parts[3]=="0"&&parts[4]=="0"?0:id;
        var cfg=Plugin.Current.Configuration;
        int preferred=Preferences.Select(names,Voice(http,series),cfg.VoicePriorities??"");
        int? chosen=http.Items[Explicit] as int?;
        if(!tracks.Any(a=>a.Index==chosen))chosen=null;
        int? auto=preferred>=0?tracks[preferred].Index:source.DefaultAudioStreamIndex;
        source.DefaultAudioStreamIndex=chosen??auto;
        if(playback==null||series==0||!cfg.RememberVoice||http.Items[ItemKey] is not Guid itemId)return;
        var key=(http.User.GetUserId(),http.User.GetDeviceId(),itemId);
        var previous=Lookup(http,itemId,null);
        var state=new State(series,tracks.Select((t,i)=>(t.Index,Name:names[i])).ToDictionary(t=>t.Index,t=>t.Name),
            source.DefaultAudioStreamIndex,chosen);
        // Jellyfin can already set the default to the explicit choice before this filter runs.
        if(previous!=null&&previous.Last!=state.Last&&preferred<0)state.Requested=state.Last;
        if(!string.IsNullOrEmpty(playback.PlaySessionId))
            Sessions.Set((http.User.GetUserId(),itemId,playback.PlaySessionId),state,new MemoryCacheEntryOptions().SetSize(1).SetSlidingExpiration(TimeSpan.FromHours(5)));
        Sessions.Set((key,""),state,new MemoryCacheEntryOptions().SetSize(1).SetSlidingExpiration(TimeSpan.FromHours(5)));
    }
}
