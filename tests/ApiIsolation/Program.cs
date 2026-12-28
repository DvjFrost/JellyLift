using System.Runtime.Loader;
using System.Reflection;
using System.Security.Claims;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Abstractions;
using Microsoft.AspNetCore.Mvc.Filters;
using Microsoft.AspNetCore.Routing;

var context=new AssemblyLoadContext("IsolatedLift");
context.Resolving+=(ctx,name)=>{
    if(name.Name=="Jellyfin.Api")throw new FileNotFoundException(name.FullName);
    var file=Path.GetFullPath($".lab/jellyfin/{name.Name}.dll");
    return File.Exists(file)?ctx.LoadFromAssemblyPath(file):null;
};
var plugin=context.LoadFromAssemblyPath(Path.GetFullPath(args[0]));
T Filter<T>(string name)=>(T)Activator.CreateInstance(plugin.GetType("Lift."+name,true)!)!;
var voice=Filter<IAsyncActionFilter>("VoiceFilter");
var labels=Filter<IAsyncResultFilter>("TrackLabels");
var http=new DefaultHttpContext();
http.Request.Method="GET";
http.Request.Path="/System/Info/Public";
var action=new ActionContext(http,new RouteData(),new ActionDescriptor());
var filters=new List<IFilterMetadata>();
var controller=new object();
var values=new Dictionary<string,object?>();
bool passed=false;
await voice.OnActionExecutionAsync(new(action,filters,values,controller),async ()=>{
    var result=new OkObjectResult(new {Version="12.4"});
    await labels.OnResultExecutionAsync(new(action,filters,result,controller),()=>{
        passed=true;
        return Task.FromResult(new ResultExecutedContext(action,filters,result,controller));
    });
    return new ActionExecutedContext(action,filters,controller);
});
if(!passed || plugin.GetReferencedAssemblies().Any(a=>a.Name=="Jellyfin.Api"))throw new Exception("API dependency");
var id=Guid.NewGuid();
http.User=new ClaimsPrincipal(new ClaimsIdentity(new[]{
    new Claim("Jellyfin-UserId",id.ToString("N")),new Claim("Jellyfin-Client","Android"),new Claim("Jellyfin-DeviceId","phone")
},"test"));
var helpers=plugin.GetType("Lift.RequestIdentity",true)!;
object? Read(string name)=>helpers.GetMethod(name)!.Invoke(null,[http.User]);
if(!id.Equals(Read("GetUserId"))||!"phone".Equals(Read("GetDeviceId"))||!"Android".Equals(Read("GetClient")))throw new Exception("claims");
values["itemId"]=Guid.NewGuid();
values["playbackInfoDto"]=new PlaybackInfoDto(false,7);
await voice.OnActionExecutionAsync(new(action,filters,values,controller),()=>Task.FromResult(new ActionExecutedContext(action,filters,controller)));
if(!http.Items.Values.Contains(7)||!http.Items.Values.Contains(true))throw new Exception("playback options");
Console.WriteLine("PASS public endpoint filters, claims and playback body without Jellyfin.Api");
var downloadController=plugin.GetType("Lift.DownloadsController",true)!;
var attrs=downloadController.GetCustomAttributesData().Select(a=>a.AttributeType.Name).ToArray();
if(!attrs.Contains("AuthorizeAttribute") || !attrs.Contains("DownloadPermissionAttribute"))
    throw new InvalidOperationException("Downloads must require Jellyfin login and download authorization");
if(downloadController.GetMethods().SelectMany(m=>m.GetCustomAttributesData()).Any(a=>a.AttributeType.Name=="AllowAnonymousAttribute"))
    throw new InvalidOperationException("Anonymous access on downloads downloadController");
Console.WriteLine("PASS download authorization filters");
record PlaybackInfoDto(bool? EnableDirectPlay,int? AudioStreamIndex);
