using System.Security.Claims;
using Microsoft.eShopWeb.PublicApi.Payments;

namespace Microsoft.eShopWeb.PublicApi.PaymentEndpoints;

internal static class EndpointUser
{
    /// <summary>The shopper identity is the username in the JWT (the only identity claim the token carries).</summary>
    public static string Buyer(ClaimsPrincipal user) =>
        user.Identity?.Name ?? throw new PaymentException(401, "unauthenticated", "The token carries no user name.");
}
