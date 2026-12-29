using System.Net;
using System.Security.Claims;
using System.Threading.Tasks;
using BlazorShared.Models;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Identity;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.eShopWeb.PublicApi.Maxio;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

internal static class SubscriptionCaller
{
    /// <summary>The caller is whoever the JWT says: its Name claim, resolved to the Identity user. Never request-supplied.</summary>
    public static async Task<BillingUser?> ResolveAsync(ClaimsPrincipal principal, UserManager<ApplicationUser> userManager)
    {
        var name = principal.FindFirst(ClaimTypes.Name)?.Value ?? principal.Identity?.Name;
        if (string.IsNullOrWhiteSpace(name)) return null;
        var user = await userManager.FindByNameAsync(name);
        return user is null ? null : new BillingUser(user.Id, user.Email, user.UserName);
    }

    public static IResult Error(HttpStatusCode status, string message) =>
        Results.Content(new ErrorDetails { StatusCode = (int)status, Message = message }.ToString(), "application/json", statusCode: (int)status);

    public static IResult Error(BillingException ex) => Error(ex.Status, ex.Message);

    public static IResult Unauthorized() => Error(HttpStatusCode.Unauthorized, "Unknown user.");
}
