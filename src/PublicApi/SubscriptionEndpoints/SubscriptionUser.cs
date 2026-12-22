using System.Security.Claims;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

/// <summary>
/// Resolves the calling user's eShopOnWeb username from the JWT.
/// This repo's tokens carry the username under <see cref="ClaimTypes.Name"/> (and, after
/// JwtBearer's inbound claim mapping, possibly under "unique_name"); the username is the
/// stable external reference used for the Maxio customer and the subscription claim.
/// </summary>
internal static class SubscriptionUser
{
    public static string? GetUsername(ClaimsPrincipal user) =>
        user.FindFirst(ClaimTypes.Name)?.Value
        ?? user.FindFirst("unique_name")?.Value
        ?? user.Identity?.Name;
}