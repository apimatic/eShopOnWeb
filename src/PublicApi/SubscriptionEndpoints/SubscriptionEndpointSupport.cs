using System.Security.Claims;
using Microsoft.eShopWeb.PublicApi.Maxio;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

internal static class SubscriptionEndpointSupport
{
    public const string TAG = "SubscriptionEndpoints";

    /// <summary>The caller's identity comes from the JWT (ClaimTypes.Name), never from the request.</summary>
    public static string UserName(ClaimsPrincipal user)
        => user.FindFirstValue(ClaimTypes.Name)
           ?? throw new MaxioGatewayException(System.Net.HttpStatusCode.Unauthorized, "The token carries no user name.");
}
