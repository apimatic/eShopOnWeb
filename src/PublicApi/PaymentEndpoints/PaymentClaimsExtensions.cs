using System.Security.Claims;
using Microsoft.eShopWeb.ApplicationCore.Exceptions;

namespace Microsoft.eShopWeb.PublicApi.PaymentEndpoints;

public static class PaymentClaimsExtensions
{
    public static string GetBuyerId(this ClaimsPrincipal? user)
    {
        var name = user?.Identity?.Name;
        if (string.IsNullOrWhiteSpace(name))
        {
            name = user?.FindFirst(ClaimTypes.Name)?.Value
                ?? user?.FindFirst("unique_name")?.Value
                ?? user?.FindFirst("name")?.Value;
        }

        if (string.IsNullOrWhiteSpace(name))
        {
            throw new PaymentOperationException(401, "UNAUTHENTICATED", "A signed-in shopper is required.");
        }

        return name;
    }

    public static bool IsAdministrator(this ClaimsPrincipal? user) =>
        user?.IsInRole(BlazorShared.Authorization.Constants.Roles.ADMINISTRATORS) == true ||
        user?.IsInRole("Administrators") == true;
}
