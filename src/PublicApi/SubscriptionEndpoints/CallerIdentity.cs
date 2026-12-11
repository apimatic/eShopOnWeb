using System.Security.Claims;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

internal static class CallerIdentity
{
    /// <summary>
    /// The caller's user name, from the JWT's <see cref="ClaimTypes.Name"/> claim (what
    /// <c>IdentityTokenClaimService</c> issues). Null when the token carries none.
    /// </summary>
    public static string? UserName(ClaimsPrincipal user)
    {
        var name = user.FindFirstValue(ClaimTypes.Name) ?? user.Identity?.Name;
        return string.IsNullOrWhiteSpace(name) ? null : name.Trim();
    }
}
