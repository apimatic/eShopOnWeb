using System.Security.Claims;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

/// <summary>
/// Reads the eShopOnWeb identity from a validated JWT. The token service issues
/// the user name as the <c>name</c> claim; the other lookups cover clients that
/// send the standard email/UPN claims instead.
/// </summary>
internal static class SubscriptionIdentity
{
    public static string? GetEmail(ClaimsPrincipal user)
    {
        var value = user.FindFirstValue(ClaimTypes.Name)
            ?? user.FindFirstValue("unique_name")
            ?? user.FindFirstValue("name")
            ?? user.FindFirstValue("preferred_username")
            ?? user.FindFirstValue(ClaimTypes.Email)
            ?? user.FindFirstValue(ClaimTypes.Upn)
            ?? user.Identity?.Name;

        return string.IsNullOrWhiteSpace(value) ? null : value.Trim();
    }
}
