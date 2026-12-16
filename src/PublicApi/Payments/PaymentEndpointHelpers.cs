using System.Security.Claims;

namespace Microsoft.eShopWeb.PublicApi.Payments;

internal static class PaymentEndpointHelpers
{
    public static string RequireBuyer(ClaimsPrincipal user)
    {
        var name = user.Identity?.Name
            ?? user.FindFirst(ClaimTypes.Name)?.Value
            ?? user.FindFirst("name")?.Value
            ?? user.FindFirst("unique_name")?.Value;

        if (string.IsNullOrWhiteSpace(name))
        {
            throw new PaymentException(401, "Authenticated caller identity is missing from the token.");
        }
        return name;
    }
}
