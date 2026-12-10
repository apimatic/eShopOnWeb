using System.Security.Claims;
using Microsoft.eShopWeb.PublicApi.Billing;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

internal static class EndpointUser
{
    /// <summary>The caller's identity comes from the JWT (the Name claim holds the Identity user name).</summary>
    public static string UserName(this ClaimsPrincipal user) =>
        user.Identity?.Name is { Length: > 0 } name
            ? name
            : throw new BillingException(401, "The token does not identify a user.");
}
