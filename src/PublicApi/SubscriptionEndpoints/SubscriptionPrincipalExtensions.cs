using System.Security.Claims;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

/// <summary>
/// Extracts the authenticated eShopOnWeb user name from a JWT principal.
/// The token is issued by AuthEndpoints/AuthenticateEndpoint via IdentityTokenClaimService,
/// which places the user name in the ClaimTypes.Name claim (rendered as "unique_name" in the JWT).
/// </summary>
internal static class SubscriptionPrincipalExtensions
{
    public static string? GetUserName(this ClaimsPrincipal? principal)
    {
        if (principal?.Identity is null || !principal.Identity.IsAuthenticated)
        {
            return null;
        }

        return principal.FindFirst(ClaimTypes.Name)?.Value
               ?? principal.FindFirst("unique_name")?.Value
               ?? principal.FindFirst("name")?.Value
               ?? principal.Identity.Name;
    }
}