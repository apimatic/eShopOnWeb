using System;
using System.Linq;
using System.Security.Claims;

namespace Microsoft.eShopWeb.PublicApi.MaxioBilling;

public static class CallerIdentity
{
    public static string Username(ClaimsPrincipal user)
    {
        var username = user.Identity?.Name
                       ?? user.FindFirst(ClaimTypes.Name)?.Value;

        if (string.IsNullOrWhiteSpace(username))
        {
            throw new BillingException(401, "The caller is not authenticated.");
        }

        return username;
    }
}
