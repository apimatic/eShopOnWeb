using System.Security.Claims;
using Microsoft.eShopWeb.PublicApi.Subscriptions;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

internal static class SubscriptionEndpointBase
{
    /// <summary>Default target for POST /api/subscriptions when the body names no plan.</summary>
    public const string DefaultPlanHandle = "eshop-pro";

    /// <summary>The caller's identity comes from the JWT (the Name claim is the eShop user name).</summary>
    public static string UserName(ClaimsPrincipal user)
    {
        var name = user.FindFirst(ClaimTypes.Name)?.Value ?? user.Identity?.Name;
        if (string.IsNullOrWhiteSpace(name))
            throw new SubscriptionException(401, "The token carries no user identity.");
        return name;
    }

    public static string RequirePlan(PlanHandleRequest? request, string? fallback = null)
    {
        var handle = request?.Resolve() ?? fallback;
        if (string.IsNullOrWhiteSpace(handle))
            throw new SubscriptionException(400, "A plan handle is required.");
        return handle;
    }
}
