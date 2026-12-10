using System.Security.Claims;
using Microsoft.eShopWeb.PublicApi.Studio;

namespace Microsoft.eShopWeb.PublicApi.StudioEndpoints;

internal static class StudioEndpointSupport
{
    public const string TAG = "StudioEndpoints";

    /// <summary>The caller's eShop identity comes from the JWT, never from the request.</summary>
    public static string UserName(ClaimsPrincipal user)
        => user.FindFirstValue(ClaimTypes.Name) is { Length: > 0 } name
            ? name
            : throw new StudioException(401, "The token does not identify a user.");
}
