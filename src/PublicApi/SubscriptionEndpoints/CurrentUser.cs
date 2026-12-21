using System.Security.Claims;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

/// <summary>
/// Resolves the caller's eShopOnWeb identity from the JWT. The token issued by
/// IdentityTokenClaimService carries the username as <see cref="ClaimTypes.Name"/>; after
/// inbound claim mapping the principal may expose it through several claim types, so each
/// known shape is tried before falling back to the principal's Identity.Name.
/// </summary>
internal static class CurrentUser
{
    public static string? GetName(ClaimsPrincipal user)
    {
        if (user.Identity is not { IsAuthenticated: true })
        {
            return null;
        }

        var name = user.FindFirst(ClaimTypes.Name)?.Value
            ?? user.FindFirst("unique_name")?.Value
            ?? user.FindFirst("name")?.Value
            ?? user.Identity.Name;

        return string.IsNullOrWhiteSpace(name) ? null : name;
    }
}