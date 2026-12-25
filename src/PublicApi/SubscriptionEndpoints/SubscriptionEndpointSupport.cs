using System.Collections.Generic;
using System.Security.Claims;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Http;
using Microsoft.eShopWeb.ApplicationCore.Exceptions;
using Microsoft.eShopWeb.Infrastructure.Identity;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

internal static class SubscriptionEndpointSupport
{
    public static async Task<ApplicationUser?> GetCallerAsync(ClaimsPrincipal principal, UserManager<ApplicationUser> userManager)
    {
        var userName = principal.Identity?.Name;
        if (string.IsNullOrWhiteSpace(userName))
            return null;

        return await userManager.FindByNameAsync(userName);
    }

    public static IResult BillingError(SubscriptionBillingException error)
    {
        var extensions = new Dictionary<string, object?>
        {
            ["code"] = error.Code
        };
        if (error.OutcomeUnknown)
            extensions["outcomeUnknown"] = true;

        return Results.Problem(
            statusCode: error.StatusCode,
            title: error.StatusCode >= 500 ? "Billing service unavailable" : "Subscription request rejected",
            detail: error.Message,
            extensions: extensions);
    }
}
