using Jellyfin.Data;
using Jellyfin.Database.Implementations.Entities;
using Jellyfin.Database.Implementations.Enums;
using MediaBrowser.Common.Net;
using MediaBrowser.Controller.Devices;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.Net;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Filters;
using Microsoft.Extensions.DependencyInjection;

namespace Lift;

// Configuration grants write access to a specific destination, never to arbitrary client paths.
internal sealed class DownloadAccess(ILibraryManager library, User user, bool remote)
{
    internal Guid Owner => user.Id;
    internal bool Remote => remote;
    internal bool Admin => user.HasPermission(PermissionKind.IsAdministrator);
    internal bool Manage(Guid? owner) => Admin || owner == Owner;

    internal static DownloadAccess? ForUser(ILibraryManager library, IUserManager users, Guid id, bool remote)
    {
        var u=users.GetUserById(id);
        if (u==null || u.HasPermission(PermissionKind.IsDisabled) ||
            (remote && !u.HasPermission(PermissionKind.EnableRemoteAccess)) ||
            !u.IsParentalScheduleAllowed()) return null;
        if (!u.HasPermission(PermissionKind.IsAdministrator) &&
            (!u.HasPermission(PermissionKind.EnableContentDownloading) ||
             !u.HasPermission(PermissionKind.EnableMediaPlayback))) return null;
        return new DownloadAccess(library,u,remote);
    }

    internal static async Task<DownloadAccess?> ForRequest(HttpContext http)
    {
        var sp=http.RequestServices;
        if(http.User.Identity?.IsAuthenticated!=true || http.Connection.RemoteIpAddress is not {} ip)return null;
        var auth=await sp.GetRequiredService<IAuthorizationContext>().GetAuthorizationInfo(http);
        if(!auth.IsAuthenticated || auth.IsApiKey || auth.UserId==Guid.Empty ||
           string.IsNullOrEmpty(auth.DeviceId) || string.IsNullOrEmpty(auth.Token))return null;
        if(ip.IsIPv4MappedToIPv6)ip=ip.MapToIPv4();
        var access=ForUser(sp.GetRequiredService<ILibraryManager>(),sp.GetRequiredService<IUserManager>(),
            auth.UserId,!sp.GetRequiredService<INetworkManager>().IsInLocalNetwork(ip));
        return access!=null && sp.GetRequiredService<IDeviceManager>().CanAccessDevice(access.Account,auth.DeviceId)
            ? access : null;
    }

    private User Account => user;
    private bool Folder(Guid id) => user.HasPermission(PermissionKind.EnableAllFolders) ||
        user.GetPreferenceValues<Guid>(PreferenceKind.EnabledFolders).Contains(id);

    internal bool Visible(string path)
    {
        var item=library.FindByPath(path,Directory.Exists(path));
        if(item==null || !item.IsVisible(user,false) ||
            item.GetPlayAccess(user)!=MediaBrowser.Model.Library.PlayAccess.Full) return false;
        return library.GetCollectionFolders(item).Any(f=>Folder(f.Id));
    }

    internal bool Target(DownloadDestination d) => Admin ||
        (Guid.TryParse(d.LibraryId,out var id) && Folder(id) &&
        (Plugin.Current.Configuration.DownloadTargets??[]).Contains(d.Id,StringComparer.Ordinal));

    internal object[] Choices(IEnumerable<DownloadDestination> all) => all.Where(Target)
        .Select(d=>(object)new { d.Id,d.Name,d.Series,Path=Admin?d.Path:null }).ToArray();

    internal static DownloadAccess Current(HttpContext http)=>(DownloadAccess)http.Items[typeof(DownloadAccess)]!;
}

[AttributeUsage(AttributeTargets.Class)]
internal sealed class DownloadPermissionAttribute(bool adminOnly=false):Attribute,IAsyncActionFilter
{
    public async Task OnActionExecutionAsync(ActionExecutingContext context,ActionExecutionDelegate next)
    {
        var http=context.HttpContext;
        http.Response.Headers.CacheControl="private, no-store";
        var access=await DownloadAccess.ForRequest(http);
        if(access==null || (adminOnly && !access.Admin)){
            context.Result=new StatusCodeResult(403);
            return;
        }
        http.Items[typeof(DownloadAccess)]=access;
        await next();
    }
}