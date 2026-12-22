using System.Security.Claims;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

/// <summary>
/// Extracts the authenticated eShopOnWeb user name from the JWT. The token
/// issued by the authenticate endpoint carries the user name as the standard
/// name claim.
/// </summary>
internal static class CurrentShopper
{
    public static string? GetUsername(ClaimsPrincipal? principal)
    {
        if (principal?.Identity is not { IsAuthenticated: true })
        {
            return null;
        }

        return principal.FindFirst(ClaimTypes.Name)?.Value
            ?? principal.FindFirst("name")?.Value
            ?? principal.FindFirst("unique_name")?.Value;
    }
}