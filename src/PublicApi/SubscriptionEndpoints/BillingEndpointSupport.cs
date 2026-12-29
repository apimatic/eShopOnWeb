using System.Security.Claims;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Identity;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.eShopWeb.PublicApi.Billing;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

internal static class BillingEndpointSupport
{
    /// <summary>The caller's identity comes only from the JWT's name claim.</summary>
    public static async Task<BillingCaller?> ResolveCaller(ClaimsPrincipal user, UserManager<ApplicationUser> users)
    {
        var name = user.FindFirstValue(ClaimTypes.Name);
        if (string.IsNullOrWhiteSpace(name)) return null;

        var appUser = await users.FindByNameAsync(name);
        var email = appUser?.Email;
        if (string.IsNullOrWhiteSpace(email))
            email = name.Contains('@') ? name : null;
        if (email is null) return null;

        var local = email.Split('@')[0];
        return new BillingCaller(name, email, string.IsNullOrWhiteSpace(local) ? "Shopper" : local, "Shopper");
    }

    public static IResult Unauthorized() => Results.Unauthorized();

    public static IResult Failure(BillingException ex) =>
        Results.Json(new { statusCode = ex.StatusCode, message = ex.Message }, statusCode: ex.StatusCode);
}
