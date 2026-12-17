using System;
using System.Security.Claims;
using System.Threading.Tasks;
using BlazorShared.Models;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Identity;
using Microsoft.eShopWeb.ApplicationCore.Billing;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.Extensions.Logging;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionBilling;

internal static class SubscriptionEndpointHelpers
{
    public static async Task<ApplicationUser?> ResolveUserAsync(ClaimsPrincipal user, UserManager<ApplicationUser> userManager)
    {
        var userName = user.Identity?.Name ?? user.FindFirstValue(ClaimTypes.Name);
        if (string.IsNullOrWhiteSpace(userName))
        {
            return null;
        }

        return await userManager.FindByNameAsync(userName);
    }

    public static IResult Error(SubscriptionBillingException ex, Guid correlationId, ILogger logger)
    {
        logger.LogWarning(
            "Subscription billing request failed. StatusCode={StatusCode}, Kind={Kind}. CorrelationId={CorrelationId}",
            ex.StatusCode,
            ex.Kind,
            correlationId);
        return Results.Json(
            new ErrorDetails { StatusCode = ex.StatusCode, Message = ex.Message },
            statusCode: ex.StatusCode);
    }

    public static IResult UnauthorizedUser(Guid correlationId)
    {
        return Results.Json(
            new ErrorDetails { StatusCode = StatusCodes.Status401Unauthorized, Message = "The authenticated user could not be resolved." },
            statusCode: StatusCodes.Status401Unauthorized);
    }
}
