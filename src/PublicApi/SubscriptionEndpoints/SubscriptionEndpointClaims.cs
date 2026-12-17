using System.IdentityModel.Tokens.Jwt;
using System.Security.Claims;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

internal static class SubscriptionEndpointClaims
{
    public static string? GetUsername(ClaimsPrincipal user)
    {
        return user.Identity?.Name
               ?? user.FindFirst(ClaimTypes.Name)?.Value
               ?? user.FindFirst(JwtRegisteredClaimNames.UniqueName)?.Value
               ?? user.FindFirst("unique_name")?.Value;
    }
}
