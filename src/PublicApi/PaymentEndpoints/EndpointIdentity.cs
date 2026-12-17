using System.Security.Claims;
using Microsoft.AspNetCore.Http;
using Microsoft.eShopWeb.Infrastructure.Payments;

namespace Microsoft.eShopWeb.PublicApi.PaymentEndpoints;

public static class EndpointIdentity
{
    public static string RequireBuyerId(IHttpContextAccessor accessor)
    {
        var user = accessor.HttpContext?.User;
        var buyerId = user?.Identity?.Name
            ?? user?.FindFirst(ClaimTypes.Name)?.Value
            ?? user?.FindFirst("name")?.Value
            ?? user?.FindFirst("unique_name")?.Value;

        if (string.IsNullOrWhiteSpace(buyerId))
        {
            throw new PaymentOperationException(401, "UNAUTHENTICATED", "A signed-in user is required.");
        }

        return buyerId;
    }

    public static bool IsAdministrator(IHttpContextAccessor accessor)
    {
        var user = accessor.HttpContext?.User;
        return user?.IsInRole(BlazorShared.Authorization.Constants.Roles.ADMINISTRATORS) == true
            || user?.HasClaim(ClaimTypes.Role, BlazorShared.Authorization.Constants.Roles.ADMINISTRATORS) == true;
    }
}
