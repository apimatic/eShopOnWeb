using System.Security.Claims;
using Microsoft.eShopWeb.PublicApi.Maxio;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

internal static class CallerIdentity
{
    /// <summary>The caller's user name, taken from the JWT (the only identity the token carries).</summary>
    public static string Name(ClaimsPrincipal user) =>
        user.Identity?.Name is { Length: > 0 } n
            ? n
            : throw new BillingException(401, "The token carries no user name.");
}
