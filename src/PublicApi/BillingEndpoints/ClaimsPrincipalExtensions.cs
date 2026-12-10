using System.Security.Claims;
using Microsoft.eShopWeb.PublicApi.Billing;

namespace Microsoft.eShopWeb.PublicApi.BillingEndpoints;

public static class ClaimsPrincipalExtensions
{
    /// <summary>The caller's identity from the JWT (its name claim); the Maxio customer reference.</summary>
    public static string UserName(this ClaimsPrincipal user)
    {
        var name = user.Identity?.Name;
        if (string.IsNullOrWhiteSpace(name))
            throw new MaxioProblemException(401, "The token carries no user name.");
        return name;
    }
}
