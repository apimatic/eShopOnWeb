using System.Security.Claims;
using Microsoft.eShopWeb.ApplicationCore.Exceptions;

namespace Microsoft.eShopWeb.PublicApi;

public static class ClaimsPrincipalExtensions
{
    public static string GetRequiredCallerIdentity(this ClaimsPrincipal? user)
    {
        if (user?.Identity?.IsAuthenticated != true)
        {
            throw new PaymentOperationException(401, "UNAUTHENTICATED", "A signed-in shopper is required.");
        }

        var identity = user.FindFirstValue(ClaimTypes.Name)
            ?? user.FindFirstValue("unique_name")
            ?? user.FindFirstValue(ClaimTypes.Email)
            ?? user.Identity.Name;

        if (string.IsNullOrWhiteSpace(identity))
        {
            throw new PaymentOperationException(401, "UNAUTHENTICATED", "The authentication token does not contain a user identity.");
        }

        return identity;
    }
}
