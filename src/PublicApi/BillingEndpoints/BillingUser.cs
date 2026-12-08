using System.Security.Claims;
using Microsoft.eShopWeb.PublicApi.Billing;

namespace Microsoft.eShopWeb.PublicApi.BillingEndpoints;

public static class BillingUser
{
    /// <summary>The caller's identity comes from the JWT only, never from the request.</summary>
    public static string Name(ClaimsPrincipal user)
    {
        var name = user.FindFirstValue(ClaimTypes.Name);
        if (string.IsNullOrWhiteSpace(name)) throw new BillingException(401, "The token carries no user identity.");
        return name;
    }
}
