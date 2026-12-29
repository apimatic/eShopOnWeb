using System.Security.Claims;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Identity;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.eShopWeb.PublicApi.Billing;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

internal static class SubscriptionEndpointSupport
{
    /// <summary>The caller's identity comes from the JWT (name claim); the Maxio customer reference is the user id.</summary>
    public static async Task<BillingUser?> ResolveUserAsync(ClaimsPrincipal principal, UserManager<ApplicationUser> userManager)
    {
        var name = principal.Identity?.Name ?? principal.FindFirstValue(ClaimTypes.Name);
        if (string.IsNullOrEmpty(name))
            return null;
        var user = await userManager.FindByNameAsync(name);
        return user is null ? null : new BillingUser { Id = user.Id, UserName = user.UserName, Email = user.Email };
    }

    /// <summary>One mapping from billing failure kind to HTTP outcome, used by every subscription endpoint.</summary>
    public static IResult ToResult(BillingException ex) => ex.Failure switch
    {
        BillingFailure.InvalidPlan => Results.Problem(ex.Message, statusCode: StatusCodes.Status400BadRequest),
        BillingFailure.NotFound => Results.Problem(ex.Message, statusCode: StatusCodes.Status404NotFound),
        BillingFailure.Rejected => Results.Problem(ex.Message, statusCode: StatusCodes.Status422UnprocessableEntity),
        _ => Results.Problem(ex.Message, statusCode: StatusCodes.Status503ServiceUnavailable),
    };
}
