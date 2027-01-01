using System;
using System.Security.Claims;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Identity;
using Microsoft.eShopWeb.ApplicationCore.Billing;
using Microsoft.eShopWeb.Infrastructure.Identity;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

internal static class SubscriptionSupport
{
    /// <summary>The caller is whoever the JWT names; the identity never comes from the request body.</summary>
    public static async Task<SubscriberIdentity?> ResolveCallerAsync(ClaimsPrincipal principal, UserManager<ApplicationUser> users)
    {
        var name = principal.Identity?.Name ?? principal.FindFirstValue(ClaimTypes.Name);
        if (string.IsNullOrWhiteSpace(name)) return null;
        var user = await users.FindByNameAsync(name);
        if (user == null) return null;
        return new SubscriberIdentity(user.Id, user.UserName ?? name, user.Email ?? user.UserName ?? name);
    }

    public static IResult ToResult(BillingException ex) => ex.Failure switch
    {
        BillingFailure.Invalid => Results.BadRequest(new { message = ex.Message }),
        BillingFailure.NotFound => Results.NotFound(new { message = ex.Message }),
        BillingFailure.Conflict => Results.Conflict(new { message = ex.Message }),
        BillingFailure.Rejected => Results.Json(new { message = ex.Message }, statusCode: StatusCodes.Status422UnprocessableEntity),
        BillingFailure.Throttled => Results.Json(new { message = ex.Message }, statusCode: StatusCodes.Status503ServiceUnavailable),
        BillingFailure.Timeout => Results.Json(new { message = ex.Message }, statusCode: StatusCodes.Status504GatewayTimeout),
        _ => Results.Json(new { message = ex.Message }, statusCode: StatusCodes.Status502BadGateway),
    };
}
