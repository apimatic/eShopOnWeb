using System.Security.Claims;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

internal static class PrincipalExtensions
{
    /// <summary>
    /// Resolves the caller's user name (e-mail address) from the JWT. The token issued by
    /// api/authenticate carries ClaimTypes.Name; "unique_name" and Identity.Name are checked
    /// as equivalents in case claim-type mapping differs.
    /// </summary>
    public static string? GetUserName(this ClaimsPrincipal principal)
    {
        return principal.FindFirst(ClaimTypes.Name)?.Value
            ?? principal.FindFirst("unique_name")?.Value
            ?? principal.Identity?.Name;
    }
}