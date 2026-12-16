using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Claims;

namespace Microsoft.eShopWeb.PublicApi;

public static class ClaimsPrincipalExtensions
{
    public static string GetShopperId(this ClaimsPrincipal user)
    {
        var name = user.Identity?.Name;
        if (string.IsNullOrWhiteSpace(name))
        {
            name = user.FindFirstValue(ClaimTypes.Name)
                ?? user.FindFirstValue("unique_name")
                ?? user.FindFirstValue("name")
                ?? user.FindFirstValue(ClaimTypes.NameIdentifier);
        }

        if (string.IsNullOrWhiteSpace(name))
        {
            throw new UnauthorizedAccessException("The access token does not contain a shopper identity.");
        }

        return name;
    }
}
