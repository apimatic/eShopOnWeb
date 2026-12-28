using System.Security.Claims;
using Microsoft.eShopWeb.PublicApi.Payments;

namespace Microsoft.eShopWeb.PublicApi.PaymentEndpoints;

internal static class Caller
{
    /// <summary>The caller's identity always comes from the validated JWT, never from the request.</summary>
    public static string BuyerId(ClaimsPrincipal user) =>
        user.Identity?.Name is { Length: > 0 } name
            ? name
            : throw new PaymentException(401, "unauthenticated", "The token does not identify a user.");
}
