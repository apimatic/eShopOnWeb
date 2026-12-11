using System.Security.Claims;
using Microsoft.eShopWeb.PublicApi.Billing;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

internal static class CallerIdentity
{
    /// <summary>The signed-in shopper, taken from the JWT only.</summary>
    public static string UserName(ClaimsPrincipal user) =>
        user.FindFirstValue(ClaimTypes.Name) is { Length: > 0 } n ? n : throw new BillingException(401, "The token carries no user name.");
}
