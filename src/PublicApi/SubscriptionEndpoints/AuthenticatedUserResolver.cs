using System.Security.Claims;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

/// <summary>
/// Resolves the authenticated caller's username from the JWT claims.
/// The eShopOnWeb tokens carry the username in ClaimTypes.Name; depending on
/// claim-type mapping it may surface as "unique_name" or "name" instead.
/// </summary>
public static class AuthenticatedUserResolver
{
    public static string? ResolveUserName(ClaimsPrincipal? principal)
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