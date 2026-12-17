using System.IdentityModel.Tokens.Jwt;
using System.Security.Claims;
using Microsoft.AspNetCore.Http;

namespace Microsoft.eShopWeb.PublicApi.Payments;

public static class CurrentUser
{
    public static string GetRequiredIdentity(HttpContext? context)
    {
        var user = context?.User;
        var identity = user?.FindFirst(ClaimTypes.Name)?.Value
            ?? user?.FindFirst(JwtRegisteredClaimNames.Sub)?.Value
            ?? user?.Identity?.Name;
        if (string.IsNullOrWhiteSpace(identity))
        {
            throw new PaymentOperationException(401, "UNAUTHENTICATED", "An authenticated shopper identity is required.");
        }
        return identity;
    }

    public static System.Threading.CancellationToken RequestAborted(HttpContext? context) =>
        context?.RequestAborted ?? default;
}
