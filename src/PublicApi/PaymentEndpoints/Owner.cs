using System.Security.Claims;
using Microsoft.eShopWeb.PublicApi.Payments;

namespace Microsoft.eShopWeb.PublicApi.PaymentEndpoints;

internal static class CallerIdentity
{
    /// <summary>The shopper is whoever the JWT says: its name claim. Never taken from the request.</summary>
    public static string Owner(ClaimsPrincipal user) =>
        user.Identity?.Name is { Length: > 0 } name ? name : throw new PaymentException(401, "The token carries no user name.");
}
