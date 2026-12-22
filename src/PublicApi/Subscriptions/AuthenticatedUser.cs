using System.Security.Claims;

namespace Microsoft.eShopWeb.PublicApi.Subscriptions;

/// <summary>Helpers for reading the authenticated shopper's identity from the JWT.</summary>
public static class AuthenticatedUser
{
    /// <summary>
    /// Returns the stable user id (ClaimTypes.NameIdentifier) of the caller, or null when the
    /// token does not carry one.
    /// </summary>
    public static string? GetUserId(ClaimsPrincipal user) =>
        user.FindFirstValue(ClaimTypes.NameIdentifier);

    public static string? GetUserName(ClaimsPrincipal user) =>
        user.FindFirstValue(ClaimTypes.Name);

    public static string? GetEmail(ClaimsPrincipal user) =>
        user.FindFirstValue(ClaimTypes.Email);
}