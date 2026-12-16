using System;
using System.Linq;
using System.Security.Claims;
using Microsoft.eShopWeb.ApplicationCore.Payments;

namespace Microsoft.eShopWeb.PublicApi.Payments;

public static class IdentityExtensions
{
    public static string GetUserId(this ClaimsPrincipal principal)
    {
        var value = principal.Identity?.Name;
        if (string.IsNullOrWhiteSpace(value))
        {
            value = principal.FindFirstValue(ClaimTypes.Name)
                ?? principal.FindFirstValue("unique_name")
                ?? principal.FindFirstValue("name")
                ?? principal.FindFirstValue(ClaimTypes.Email)
                ?? principal.FindFirstValue("preferred_username");
        }

        if (string.IsNullOrWhiteSpace(value))
        {
            throw new PaymentOperationException(401, "UNAUTHENTICATED", "A signed-in shopper is required.");
        }

        return value!;
    }
}
