using System.Security.Claims;
using Microsoft.eShopWeb.PublicApi.Payments;

namespace Microsoft.eShopWeb.PublicApi.PaymentEndpoints;

internal static class PaymentEndpointSupport
{
    public const string Tag = "PaymentEndpoints";

    /// <summary>The shopper's identity comes from the JWT (the same name claim the token service issues), never from the request.</summary>
    public static string UserId(ClaimsPrincipal user) =>
        user.Identity?.Name is { Length: > 0 } name ? name : throw new PaymentException(401, "Unauthenticated.", "unauthenticated");
}
