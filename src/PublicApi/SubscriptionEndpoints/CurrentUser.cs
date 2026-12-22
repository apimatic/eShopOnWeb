using System.Security.Claims;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

/// <summary>
/// Resolves the stable identity of the authenticated caller from the JWT.
/// The tokens issued by <c>api/authenticate</c> carry the user name as the
/// identity claim, which is also the key used against the billing system.
/// </summary>
public static class CurrentUser
{
    public static string? GetName(ClaimsPrincipal? principal)
    {
        if (principal?.Identity is null || !principal.Identity.IsAuthenticated)
        {
            return null;
        }

        var name = principal.FindFirst(ClaimTypes.Name)?.Value
                   ?? principal.FindFirst("name")?.Value
                   ?? principal.FindFirst(ClaimTypes.Upn)?.Value
                   ?? principal.Identity.Name;

        return string.IsNullOrWhiteSpace(name) ? null : name;
    }
}