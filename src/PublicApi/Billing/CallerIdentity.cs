using System.Security.Claims;

namespace Microsoft.eShopWeb.PublicApi.Billing;

public static class CallerIdentity
{
    /// <summary>The signed-in user's name, from the JWT (the only identity claim the token carries).</summary>
    public static string NameOf(ClaimsPrincipal user) =>
        user.FindFirstValue(ClaimTypes.Name) ?? user.Identity?.Name
        ?? throw new BillingException(401, "The token carries no user name.");
}
