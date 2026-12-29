using System.Security.Claims;
using Microsoft.eShopWeb.PublicApi.Payments;

namespace Microsoft.eShopWeb.PublicApi.PaymentEndpoints;

internal static class EndpointSupport
{
    /// <summary>The caller's identity always comes from the token, never from the request.</summary>
    public static string UserName(ClaimsPrincipal user) =>
        user.Identity?.Name is { Length: > 0 } n ? n : throw new PaymentException(401, "unauthenticated", "The token carries no user name.");
}
