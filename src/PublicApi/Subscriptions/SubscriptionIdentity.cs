using System.Security.Claims;

namespace Microsoft.eShopWeb.PublicApi.Subscriptions;

/// <summary>
/// The PublicApi issues JWTs whose subject is the application user's name (email). That
/// token claim is the sole source of caller identity for subscription endpoints.
/// </summary>
internal static class SubscriptionIdentity
{
    public static string? GetUserName(ClaimsPrincipal user)
        => user.FindFirst(ClaimTypes.Name)?.Value ?? user.Identity?.Name;
}
