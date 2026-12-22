using System.Security.Claims;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

/// <summary>
/// Extracts the caller's identity from the JWT. The PublicApi issues tokens whose
/// subject name is the username (see IdentityTokenClaimService); depending on claim
/// type mapping the name can surface under ClaimTypes.Name or one of its short JWT
/// equivalents, so all are checked.
/// </summary>
public static class CurrentUser
{
    public static string? GetUsername(ClaimsPrincipal? principal)
    {
        if (principal?.Identity?.IsAuthenticated != true)
        {
            return null;
        }

        return principal.FindFirst(ClaimTypes.Name)?.Value
               ?? principal.FindFirst("unique_name")?.Value
               ?? principal.FindFirst("name")?.Value
               ?? principal.Identity?.Name;
    }
}