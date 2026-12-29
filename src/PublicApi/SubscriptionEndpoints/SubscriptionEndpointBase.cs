using System.Security.Claims;
using Microsoft.eShopWeb.PublicApi.Maxio;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

internal static class SubscriptionCaller
{
    /// <summary>The caller's identity comes from the JWT only (the user name claim).</summary>
    public static string UserName(ClaimsPrincipal user) =>
        user.FindFirst(ClaimTypes.Name)?.Value is { Length: > 0 } name
            ? name
            : throw new SubscriptionException(401, "Caller identity is missing from the token.");
}
