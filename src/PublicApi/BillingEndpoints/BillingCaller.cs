using System.Security.Claims;
using Microsoft.eShopWeb.PublicApi.Billing;

namespace Microsoft.eShopWeb.PublicApi.BillingEndpoints;

public static class BillingCaller
{
    /// <summary>The caller's identity comes from the JWT only.</summary>
    public static string Name(ClaimsPrincipal user) =>
        user.Identity?.Name ?? throw new BillingException(401, "Sign in to use subscriptions.");
}
