using System.Security.Claims;

namespace Microsoft.eShopWeb.PublicApi;

public static class ClaimsPrincipalExtensions
{
    public static string GetBuyerId(this ClaimsPrincipal user)
    {
        if (!string.IsNullOrWhiteSpace(user?.Identity?.Name))
        {
            return user.Identity.Name;
        }
        return user?.FindFirstValue(ClaimTypes.Name)
            ?? user?.FindFirstValue("unique_name")
            ?? user?.FindFirstValue("name")
            ?? string.Empty;
    }
}
