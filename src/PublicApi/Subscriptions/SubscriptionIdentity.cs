using System.Security.Claims;

namespace Microsoft.eShopWeb.PublicApi.Subscriptions;

internal static class SubscriptionIdentity
{
    public static string GetUserId(ClaimsPrincipal user)
    {
        return user.FindFirstValue(ClaimTypes.Name)
            ?? user.Identity?.Name
            ?? string.Empty;
    }
}
