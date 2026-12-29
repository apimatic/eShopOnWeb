using System.Security.Claims;
using Microsoft.eShopWeb.ApplicationCore.Exceptions;

namespace Microsoft.eShopWeb.PublicApi.PaymentEndpoints;

internal static class Caller
{
    /// <summary>The shopper id: the username claim of the JWT (the same value Order.BuyerId uses).</summary>
    public static string BuyerId(ClaimsPrincipal user) =>
        user.Identity?.Name is { Length: > 0 } name ? name : throw new PaymentException(401, "unauthenticated", "The token carries no user name.");
}
