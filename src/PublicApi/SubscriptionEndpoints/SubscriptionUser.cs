using System.Security.Claims;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

internal static class SubscriptionUser
{
    /// <summary>
    /// The JWT issued by PublicApi carries the shopper's email in the name claim. All
    /// Maxio lookups use it as the stable, app-supplied reference for that user.
    /// </summary>
    public static bool TryGetKey(ClaimsPrincipal? principal, out string userKey)
    {
        userKey = principal?.FindFirst(ClaimTypes.NameIdentifier)?.Value
            ?? principal?.FindFirst(ClaimTypes.Name)?.Value
            ?? principal?.FindFirst("name")?.Value
            ?? principal?.Identity?.Name
            ?? string.Empty;

        return !string.IsNullOrWhiteSpace(userKey);
    }
}
