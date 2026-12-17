using System.Security.Claims;
using Microsoft.AspNetCore.Http;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

public static class CallerIdentity
{
    public static string? GetUsername(HttpContext? httpContext)
    {
        var user = httpContext?.User;
        if (user == null)
        {
            return null;
        }

        return user.FindFirstValue(ClaimTypes.Name)
            ?? user.FindFirstValue("unique_name")
            ?? user.Identity?.Name;
    }
}
