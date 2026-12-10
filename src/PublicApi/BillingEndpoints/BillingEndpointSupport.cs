using System.Security.Claims;
using Microsoft.eShopWeb.PublicApi.Billing;

namespace Microsoft.eShopWeb.PublicApi.BillingEndpoints;

public static class BillingEndpointSupport
{
    public const string Tag = "BillingEndpoints";

    /// <summary>The signed-in shopper's identity, taken only from the JWT.</summary>
    public static string CallerName(ClaimsPrincipal user)
    {
        var name = user.FindFirstValue(ClaimTypes.Name)
                   ?? user.FindFirstValue("unique_name")
                   ?? user.FindFirstValue("name")
                   ?? user.Identity?.Name;
        if (string.IsNullOrWhiteSpace(name))
            throw new BillingException(401, "The token does not identify a user.");
        return name;
    }
}
