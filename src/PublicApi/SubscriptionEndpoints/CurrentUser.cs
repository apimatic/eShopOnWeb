using System.Security.Claims;
using Microsoft.AspNetCore.Http;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

/// <summary>
/// Resolves the authenticated eShopOnWeb username from the JWT caller identity.
/// Tokens issued by <c>AuthEndpoints</c> carry <see cref="ClaimTypes.Name"/>; the raw
/// JWT claim names are checked as a fallback in case claim-type mapping differs
/// between middleware versions.
/// </summary>
internal static class CurrentUser
{
    public static string? GetUsername(HttpContext httpContext)
    {
        var user = httpContext.User;
        if (user?.Identity?.IsAuthenticated != true)
        {
            return null;
        }

        return user.FindFirst(ClaimTypes.Name)?.Value
            ?? user.FindFirst("unique_name")?.Value
            ?? user.FindFirst("name")?.Value
            ?? user.Identity.Name;
    }
}