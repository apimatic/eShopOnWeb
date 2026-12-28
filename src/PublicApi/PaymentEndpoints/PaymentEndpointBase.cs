using System;
using System.Security.Claims;
using Microsoft.eShopWeb.PublicApi.PayPal;

namespace Microsoft.eShopWeb.PublicApi.PaymentEndpoints;

public static class CallerIdentity
{
    /// <summary>The shopper identity from the JWT (the app's tokens carry the user name as ClaimTypes.Name).</summary>
    public static string BuyerId(ClaimsPrincipal user)
    {
        var id = user.FindFirstValue(ClaimTypes.Name) ?? user.Identity?.Name;
        if (string.IsNullOrWhiteSpace(id))
            throw new PaymentException(401, "NO_IDENTITY", "The token carries no user identity.");
        return id;
    }
}
