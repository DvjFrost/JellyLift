using System.Security.Claims;

namespace Lift;

// Read only the server-authenticated principal. The API implementation assembly
// is private to the host on some Jellyfin installations.
internal static class RequestIdentity
{
    public static Guid GetUserId(this ClaimsPrincipal user) =>
        Guid.TryParse(user.FindFirst("Jellyfin-UserId")?.Value, out var id) ? id : Guid.Empty;
    public static string? GetDeviceId(this ClaimsPrincipal user) => user.FindFirst("Jellyfin-DeviceId")?.Value;
    public static string? GetClient(this ClaimsPrincipal user) => user.FindFirst("Jellyfin-Client")?.Value;
}
