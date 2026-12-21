using System.Security.Claims;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

/// <summary>
/// Resolves the billing identity of the caller from the JWT. The eShopOnWeb
/// username is the stable key used to map the caller to their billing-system
/// customer.
/// </summary>
internal static class BillingUser
{
    public static string? GetUsername(ClaimsPrincipal? principal)
    {
        if (principal?.Identity is null || !principal.Identity.IsAuthenticated)
        {
            return null;
        }

        return principal.FindFirstValue(ClaimTypes.Name)
            ?? principal.FindFirstValue(ClaimTypes.NameIdentifier)
            ?? principal.Identity.Name;
    }
}