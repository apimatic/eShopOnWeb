using System;
using System.Security.Claims;

namespace Microsoft.eShopWeb.PublicApi;

public static class ClaimsPrincipalExtensions
{
    /// <summary>The caller's identity from the JWT (the user name, which is also the eShop buyer id).</summary>
    public static string GetBuyerId(this ClaimsPrincipal user) =>
        user.Identity?.IsAuthenticated == true && !string.IsNullOrWhiteSpace(user.Identity.Name)
            ? user.Identity.Name
            : throw new UnauthorizedAccessException("The caller is not authenticated.");
}
