using System.Security.Claims;

namespace Microsoft.eShopWeb.PublicApi.Billing;

public static class CallerExtensions
{
    /// <summary>The caller's identity, taken from the JWT's name claim (the only identity claim the API issues).</summary>
    public static string RequireUserName(this ClaimsPrincipal principal)
    {
        var name = principal.FindFirst(ClaimTypes.Name)?.Value ?? principal.Identity?.Name;
        if (string.IsNullOrWhiteSpace(name))
            throw new BillingException(401, "The token does not identify a user.");
        return name;
    }
}
