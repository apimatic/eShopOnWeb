using System.Security.Claims;
using Microsoft.AspNetCore.Http;
using Microsoft.eShopWeb.PublicApi.Billing;

namespace Microsoft.eShopWeb.PublicApi.BillingEndpoints;

internal static class BillingHttp
{
    /// <summary>The caller's user name, from the JWT.</summary>
    public static string Username(HttpContext http)
    {
        var name = http.User.Identity?.Name ?? http.User.FindFirst(ClaimTypes.Name)?.Value;
        if (string.IsNullOrWhiteSpace(name))
            throw new BillingException(401, "The token does not identify a user.");
        return name;
    }
}
