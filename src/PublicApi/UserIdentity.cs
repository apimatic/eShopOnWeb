using System.Security.Claims;
using Microsoft.eShopWeb.ApplicationCore.Exceptions;

namespace Microsoft.eShopWeb.PublicApi;

internal static class UserIdentity
{
    public static string RequireShopper(ClaimsPrincipal principal)
    {
        var name = principal.Identity?.Name
            ?? principal.FindFirstValue(ClaimTypes.Name)
            ?? principal.FindFirstValue("unique_name")
            ?? principal.FindFirstValue("name");

        if (string.IsNullOrWhiteSpace(name))
        {
            throw new PaymentOperationException(401, "A signed-in shopper is required.");
        }

        return name!;
    }
}
