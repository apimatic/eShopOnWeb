using System.Security.Claims;
using Microsoft.eShopWeb.PublicApi.Billing;

namespace Microsoft.eShopWeb.PublicApi.BillingEndpoints;

/// <summary>
/// The caller's identity comes from the JWT: its name claim (the same value the shop uses as buyer id).
/// </summary>
public static class BuyerId
{
    public static string From(ClaimsPrincipal user) =>
        user.Identity?.Name is { Length: > 0 } name
            ? name
            : throw new BillingException(401, "The token carries no user name.");
}
