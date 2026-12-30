using System.Security.Claims;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Identity;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.eShopWeb.PublicApi.Maxio;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

internal static class SubscriptionEndpointSupport
{
    /// <summary>The caller comes from the JWT (the token carries the username); the stable id and email come from Identity.</summary>
    public static async Task<Shopper?> ResolveShopper(ClaimsPrincipal principal, UserManager<ApplicationUser> users)
    {
        var name = principal.Identity?.Name ?? principal.FindFirstValue(ClaimTypes.Name);
        if (string.IsNullOrWhiteSpace(name)) return null;
        var user = await users.FindByNameAsync(name);
        if (user is null) return null;
        return new Shopper(user.Id, user.Email ?? user.UserName ?? name);
    }

    public static IResult Fail(SubscriptionException ex) =>
        Results.Problem(detail: ex.Message, statusCode: ex.StatusCode);
}
