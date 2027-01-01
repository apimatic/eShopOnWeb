using System;
using System.Security.Claims;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Identity;
using Microsoft.eShopWeb.ApplicationCore.Exceptions;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.Extensions.Logging;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

/// <summary>Shared identity resolution and failure mapping for the subscription endpoints.</summary>
internal static class SubscriptionEndpointSupport
{
    /// <summary>The caller is whoever the JWT says (its name claim); nothing is taken from path, query or body.</summary>
    public static async Task<SubscriberIdentity?> ResolveAsync(ClaimsPrincipal principal, UserManager<ApplicationUser> userManager)
    {
        var name = principal.Identity?.Name;
        if (string.IsNullOrWhiteSpace(name)) return null;
        var user = await userManager.FindByNameAsync(name);
        return user is null ? null : new SubscriberIdentity(user.Id, user.Email);
    }

    public static int ParseId(string value) =>
        int.TryParse(value, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var id)
            ? id
            : throw new SubscriptionBillingException(SubscriptionFailureKind.InvalidRequest, "subscriptionId must be a number.");

    public static async Task<IResult> RunAsync(
        ClaimsPrincipal principal,
        UserManager<ApplicationUser> userManager,
        ILogger logger,
        string operation,
        Func<SubscriberIdentity, Task<IResult>> action)
    {
        var subscriber = await ResolveAsync(principal, userManager);
        if (subscriber is null)
            return Results.Unauthorized();
        try
        {
            return await action(subscriber);
        }
        catch (SubscriptionBillingException ex)
        {
            logger.LogWarning("{Operation} failed: {Kind}", operation, ex.Kind);
            var status = ex.Kind switch
            {
                SubscriptionFailureKind.InvalidRequest => StatusCodes.Status400BadRequest,
                SubscriptionFailureKind.NotFound => StatusCodes.Status404NotFound,
                SubscriptionFailureKind.Conflict => StatusCodes.Status409Conflict,
                SubscriptionFailureKind.Rejected => StatusCodes.Status422UnprocessableEntity,
                SubscriptionFailureKind.TimedOut => StatusCodes.Status503ServiceUnavailable,
                _ => StatusCodes.Status502BadGateway,
            };
            return Results.Json(new BlazorShared.Models.ErrorDetails { StatusCode = status, Message = ex.Message }, statusCode: status);
        }
    }
}
