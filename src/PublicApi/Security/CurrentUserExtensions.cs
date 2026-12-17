using System.Security.Claims;

namespace Microsoft.eShopWeb.PublicApi.Security;

public static class CurrentUserExtensions
{
    public static string? GetBuyerId(this ClaimsPrincipal? user)
    {
        if (user?.Identity is null || !user.Identity.IsAuthenticated)
        {
            return null;
        }

        return string.IsNullOrWhiteSpace(user.Identity.Name) ? null : user.Identity.Name;
    }
}
