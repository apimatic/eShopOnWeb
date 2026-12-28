using System.Security.Claims;
using Microsoft.eShopWeb.PublicApi.Subscriptions;
using System.Net;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

internal static class CallerIdentity
{
    /// <summary>The caller's identity always comes from the validated JWT, never from the request.</summary>
    public static string From(ClaimsPrincipal user)
    {
        var name = user.FindFirstValue(ClaimTypes.Name) ?? user.Identity?.Name;
        if (string.IsNullOrWhiteSpace(name))
            throw new SubscriptionException(HttpStatusCode.Unauthorized, "No caller identity in token.");
        return name;
    }
}
