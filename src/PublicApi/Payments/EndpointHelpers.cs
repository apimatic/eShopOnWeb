using System.Security.Claims;

namespace Microsoft.eShopWeb.PublicApi.Payments;

public static class EndpointHelpers
{
    public static string GetBuyerId(ClaimsPrincipal user)
    {
        return user.Identity?.Name
            ?? user.FindFirst(ClaimTypes.Name)?.Value
            ?? user.FindFirst("unique_name")?.Value
            ?? string.Empty;
    }

    public static bool IsAdmin(ClaimsPrincipal user)
    {
        return user.IsInRole(BlazorShared.Authorization.Constants.Roles.ADMINISTRATORS)
            || user.HasClaim(ClaimTypes.Role, BlazorShared.Authorization.Constants.Roles.ADMINISTRATORS);
    }
}
