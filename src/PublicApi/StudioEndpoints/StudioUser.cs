using System.Security.Claims;
using Microsoft.eShopWeb.PublicApi.Studio;

namespace Microsoft.eShopWeb.PublicApi.StudioEndpoints;

internal static class StudioUser
{
    /// <summary>The signed-in shopper eShop user name, taken from the JWT.</summary>
    public static string Name(ClaimsPrincipal user) =>
        user.Identity?.Name is { Length: > 0 } name ? name : throw new StudioException(401, "Sign in to use the studio.");
}
