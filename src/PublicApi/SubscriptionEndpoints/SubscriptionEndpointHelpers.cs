using System.Security.Claims;
using Microsoft.eShopWeb.PublicApi.Subscriptions;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

internal static class SubscriptionEndpointHelpers
{
    public static string UserName(ClaimsPrincipal user) =>
        user.Identity?.Name ?? throw new SubscriptionException(401, "Unauthenticated.");
}
