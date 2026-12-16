using System.IdentityModel.Tokens.Jwt;
using System.Net;
using System.Security.Claims;
using Microsoft.eShopWeb.PublicApi.Payments;

namespace Microsoft.eShopWeb.PublicApi.Payments;

public static class CallerIdentity
{
    public static string GetBuyerId(ClaimsPrincipal user)
    {
        var buyerId = user.Identity?.Name
            ?? user.FindFirst(ClaimTypes.Name)?.Value
            ?? user.FindFirst("unique_name")?.Value
            ?? user.FindFirst(ClaimTypes.NameIdentifier)?.Value
            ?? user.FindFirst(JwtRegisteredClaimNames.Sub)?.Value;

        if (string.IsNullOrWhiteSpace(buyerId))
        {
            throw new PaymentOperationException(HttpStatusCode.Unauthorized, "The caller identity is missing from the token.");
        }

        return buyerId;
    }
}
