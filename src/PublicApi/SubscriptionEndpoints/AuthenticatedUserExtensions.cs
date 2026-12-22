using System.Security.Claims;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

/// <summary>
/// Resolves the calling user's account name from a JWT-authenticated request.
/// The token issued by /api/authenticate carries the account name as a claim; depending on
/// the JwtBearer claim-mapping settings it can surface as ClaimTypes.Name, "unique_name",
/// or ClaimsIdentity.Name, so all are checked.
/// </summary>
public static class AuthenticatedUserExtensions
{
    public static string? GetUserName(this ClaimsPrincipal? principal)
    {
        if (principal?.Identity is null || !principal.Identity.IsAuthenticated)
        {
            return null;
        }

        return principal.FindFirst(ClaimTypes.Name)?.Value
            ?? principal.FindFirst("unique_name")?.Value
            ?? principal.Identity.Name;
    }
}