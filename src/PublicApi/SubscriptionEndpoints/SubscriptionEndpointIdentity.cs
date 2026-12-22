using System.Security.Claims;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

/// <summary>
/// Extracts the account identity from the JWT-authenticated principal.
/// Tokens issued by this API carry the user's name (their email address) in
/// the standard name claim; the fallbacks cover the short-form claim names
/// that JSON Web Token claim mapping can produce.
/// </summary>
internal static class SubscriptionEndpointIdentity
{
    public static string? GetUserName(ClaimsPrincipal user) =>
        user.FindFirst(ClaimTypes.Name)?.Value
        ?? user.FindFirst("unique_name")?.Value
        ?? user.FindFirst("name")?.Value
        ?? user.Identity?.Name;
}