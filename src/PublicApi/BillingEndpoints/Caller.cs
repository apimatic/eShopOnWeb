using System.Security.Claims;
using Microsoft.eShopWeb.PublicApi.Billing;

namespace Microsoft.eShopWeb.PublicApi.BillingEndpoints;

internal static class Caller
{
    /// <summary>The shopper's identity comes from the JWT: the user name claim.</summary>
    public static string Name(ClaimsPrincipal user) =>
        user.Identity?.Name ?? user.FindFirst(ClaimTypes.Name)?.Value
        ?? throw new BillingException(401, "The token does not identify a user.");
}
