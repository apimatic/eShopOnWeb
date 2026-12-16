using System.Security.Claims;
using Microsoft.AspNetCore.Http;

namespace Microsoft.eShopWeb.PublicApi;

public static class UserIdentity
{
    public static string GetUserName(HttpContext? httpContext)
    {
        var user = httpContext?.User;
        if (user is null)
        {
            return string.Empty;
        }

        return user.Identity?.Name
               ?? user.FindFirstValue(ClaimTypes.Name)
               ?? user.FindFirstValue("unique_name")
               ?? user.FindFirstValue("preferred_username")
               ?? user.FindFirstValue(ClaimTypes.NameIdentifier)
               ?? string.Empty;
    }
}
