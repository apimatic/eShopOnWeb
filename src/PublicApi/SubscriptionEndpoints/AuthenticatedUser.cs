using System.Security.Claims;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

/// <summary>
/// Resolves the authenticated caller's user name from the JWT.
/// <para>
/// This application's tokens carry the user name as a ClaimTypes.Name claim
/// (see IdentityTokenClaimService / ApiTokenHelper). Depending on the JWT claim-type mapping in effect,
/// the same value may surface under a different claim type, so all common shapes are checked.
/// </para>
/// </summary>
internal static class AuthenticatedUser
{
    public static string? GetUserName(ClaimsPrincipal? principal)
    {
        if (principal?.Identity is null || !principal.Identity.IsAuthenticated)
        {
            return null;
        }

        return principal.FindFirst(ClaimTypes.Name)?.Value
               ?? principal.FindFirst(ClaimTypes.Upn)?.Value
               ?? principal.FindFirst("unique_name")?.Value
               ?? principal.FindFirst("name")?.Value
               ?? principal.Identity.Name;
    }
}