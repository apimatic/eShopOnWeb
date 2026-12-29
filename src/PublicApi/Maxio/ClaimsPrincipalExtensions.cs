using System.Security.Claims;

namespace Microsoft.eShopWeb.PublicApi.Maxio;

public static class ClaimsPrincipalExtensions
{
    /// <summary>The caller's identity from the JWT (the user name claim); never taken from request input.</summary>
    public static string GetBillingUser(this ClaimsPrincipal user) =>
        user.FindFirstValue(ClaimTypes.Name) is { Length: > 0 } name
            ? name
            : throw new BillingException(401, "The token carries no user identity.");
}
