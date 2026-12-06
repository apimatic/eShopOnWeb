using System;
using System.Security.Claims;

namespace Microsoft.eShopWeb.PublicApi.StudioEndpoints;

internal static class StudioIdentity
{
    /// <summary>The shopper's eShop identity: the user name in the JWT. It is never read from a request body.</summary>
    public static string UserName(ClaimsPrincipal user)
        => user.FindFirst(ClaimTypes.Name)?.Value is { Length: > 0 } name
            ? name
            : throw new StudioException(401, "The token does not identify a user.");

    public static string NewCorrelationId() => Guid.NewGuid().ToString();
}
