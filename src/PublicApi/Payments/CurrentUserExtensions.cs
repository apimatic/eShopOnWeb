using System;
using System.Security.Claims;

namespace Microsoft.eShopWeb.PublicApi.Payments;

public static class CurrentUserExtensions
{
    public static string GetBuyerId(this ClaimsPrincipal user)
    {
        var buyerId = user.Identity?.Name;
        if (string.IsNullOrWhiteSpace(buyerId))
        {
            buyerId = user.FindFirst(ClaimTypes.Name)?.Value;
        }
        if (string.IsNullOrWhiteSpace(buyerId))
        {
            buyerId = user.FindFirst(ClaimTypes.NameIdentifier)?.Value;
        }
        if (string.IsNullOrWhiteSpace(buyerId))
        {
            throw new UnauthorizedAccessException("The authenticated user identity is missing.");
        }
        return buyerId;
    }

    public static bool IsAdministrator(this ClaimsPrincipal user)
    {
        return user.IsInRole(BlazorShared.Authorization.Constants.Roles.ADMINISTRATORS);
    }
}
