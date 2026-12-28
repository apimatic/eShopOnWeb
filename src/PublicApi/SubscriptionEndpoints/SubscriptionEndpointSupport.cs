using System;
using System.Security.Claims;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Identity;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.eShopWeb.PublicApi.Billing;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

internal static class SubscriptionEndpointSupport
{
    /// <summary>Identity comes from the JWT (username claim); the stable user id is the Identity user's Id.</summary>
    public static async Task<BillingUser?> ResolveUserAsync(ClaimsPrincipal principal, UserManager<ApplicationUser> users)
    {
        var name = principal.FindFirstValue(ClaimTypes.Name);
        if (string.IsNullOrEmpty(name)) return null;
        var user = await users.FindByNameAsync(name);
        if (user is null) return null;
        var email = user.Email ?? user.UserName ?? name;
        return new BillingUser(user.Id, email);
    }

    /// <summary>One mapping from billing failures to HTTP results, shared by every subscription endpoint.</summary>
    public static async Task<IResult> RunAsync(Func<Task<IResult>> action)
    {
        try
        {
            return await action();
        }
        catch (BillingException ex)
        {
            return ex.Failure switch
            {
                BillingFailure.BadRequest => Results.Problem(ex.Message, statusCode: StatusCodes.Status400BadRequest),
                BillingFailure.NotFound => Results.Problem(ex.Message, statusCode: StatusCodes.Status404NotFound),
                BillingFailure.Rejected => Results.Problem(ex.Message, statusCode: StatusCodes.Status422UnprocessableEntity),
                _ => Results.Problem(ex.Message, statusCode: StatusCodes.Status503ServiceUnavailable),
            };
        }
    }
}
