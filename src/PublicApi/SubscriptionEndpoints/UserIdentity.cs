using System.Security.Claims;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

/// <summary>
/// Reads the caller's eShopOnWeb user id (the JWT name claim) from the authenticated principal.
/// The token issued by <c>api/authenticate</c> carries the user name as <see cref="ClaimTypes.Name"/>;
/// the fallbacks cover the short-name variants a JWT bearer pipeline may surface it under.
/// </summary>
public static class UserIdentity
{
    public static string? GetUserName(ClaimsPrincipal? user)
    {
        if (user?.Identity is null || !user.Identity.IsAuthenticated)
        {
            return null;
        }

        var name = user.FindFirst(ClaimTypes.Name)?.Value
                   ?? user.FindFirst("unique_name")?.Value
                   ?? user.FindFirst("name")?.Value;

        return string.IsNullOrWhiteSpace(name) ? user.Identity.Name : name;
    }
}