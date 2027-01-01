using System.Security.Claims;
using Microsoft.eShopWeb.PublicApi.Subscriptions;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

internal static class CallerIdentity
{
    /// <summary>The caller comes from the JWT (ClaimTypes.Name), never from the request.</summary>
    public static string Username(ClaimsPrincipal user) =>
        user.FindFirstValue(ClaimTypes.Name) ?? user.Identity?.Name
        ?? throw new SubscriptionException(401, "The token carries no user name.");
}
