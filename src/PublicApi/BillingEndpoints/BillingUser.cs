using System.Security.Claims;
using Microsoft.eShopWeb.PublicApi.Billing;

namespace Microsoft.eShopWeb.PublicApi.BillingEndpoints;

public static class BillingUser
{
    /// <summary>The caller's identity comes from the JWT only; the token carries the user name in the Name claim.</summary>
    public static string Name(ClaimsPrincipal user)
    {
        var name = user.FindFirst(ClaimTypes.Name)?.Value;
        if (string.IsNullOrWhiteSpace(name)) throw new BillingException(401, "The token does not identify a user.");
        return name;
    }
}
