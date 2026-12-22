using System.Security.Claims;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

/// <summary>
/// The caller identity carried by the JWT, used to key the Maxio customer and subscriptions.
/// </summary>
internal record SubscriptionUserContext(string UserId, string? Email, string UserName)
{
    /// <summary>
    /// Extracts the caller identity from the JWT. The user id is the stable key for the Maxio
    /// customer reference; older tokens without a name identifier claim are rejected so they
    /// cannot key a different identity space than current ones.
    /// </summary>
    internal static bool TryResolve(ClaimsPrincipal principal, out SubscriptionUserContext context, out string? error)
    {
        context = null!;
        error = null;

        if (principal?.Identity?.IsAuthenticated != true)
        {
            error = "The request is not authenticated.";
            return false;
        }

        var userId = principal.FindFirstValue(ClaimTypes.NameIdentifier);
        if (string.IsNullOrWhiteSpace(userId))
        {
            error = "The bearer token does not contain a user identity claim. Please authenticate again to obtain an updated token.";
            return false;
        }

        var email = principal.FindFirstValue(ClaimTypes.Email);
        var userName = principal.FindFirstValue(ClaimTypes.Name) ?? string.Empty;
        context = new SubscriptionUserContext(userId, email, userName);
        return true;
    }
}