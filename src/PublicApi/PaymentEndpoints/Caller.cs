using System.Security.Claims;
using Microsoft.eShopWeb.ApplicationCore.Exceptions;

namespace Microsoft.eShopWeb.PublicApi.PaymentEndpoints;

internal static class Caller
{
    /// <summary>The signed-in shopper, always taken from the token - never from the request.</summary>
    public static string Id(ClaimsPrincipal user)
    {
        var name = user.FindFirst(ClaimTypes.Name)?.Value ?? user.Identity?.Name;
        if (string.IsNullOrWhiteSpace(name)) throw new PaymentException(401, "The token carries no user name.");
        return name;
    }
}
