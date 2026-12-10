using System.Security.Claims;

namespace Microsoft.eShopWeb.PublicApi.StudioEndpoints;

public static class StudioIdentity
{
    /// <summary>The caller's eShop identity, taken from the JWT (never from the request).</summary>
    public static string Username(ClaimsPrincipal user) =>
        user.Identity?.Name is { Length: > 0 } name
            ? name
            : throw new StudioException(401, "Sign in to use studio bookings.");
}
