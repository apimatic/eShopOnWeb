using System.Security.Claims;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

internal static class EndpointIdentity
{
    /// <summary>
    /// The identity issued by this API's JWT is the user name (ClaimTypes.Name).
    /// NameIdentifier is preferred when a future token provider includes it.
    /// </summary>
    public static string? GetIdentifier(ClaimsPrincipal? user)
    {
        if (user is null)
        {
            return null;
        }

        var identifier = user.FindFirst(ClaimTypes.NameIdentifier)?.Value ?? user.Identity?.Name;
        return string.IsNullOrWhiteSpace(identifier) ? null : identifier;
    }
}
