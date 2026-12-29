using System.Security.Claims;
using Microsoft.eShopWeb.PublicApi.Payments;

namespace Microsoft.eShopWeb.PublicApi.PaymentEndpoints;

internal static class CallerIdentity
{
    /// <summary>The shopper's identity comes from the JWT (the same name the token service puts in ClaimTypes.Name).</summary>
    public static string BuyerId(this ClaimsPrincipal user) =>
        user.FindFirstValue(ClaimTypes.Name) is { Length: > 0 } name
            ? name
            : throw new PaymentException(401, "unauthenticated", "The token does not identify a shopper.");
}
