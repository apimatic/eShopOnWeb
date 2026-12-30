using System;
using System.Collections.Generic;
using System.Security.Claims;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Identity;
using Microsoft.eShopWeb.ApplicationCore.Billing;
using Microsoft.eShopWeb.Infrastructure.Identity;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

/// <summary>Shared plumbing for the subscription endpoints: caller identity and error presentation.</summary>
public static class SubscriptionEndpointSupport
{
    public const string Tag = "SubscriptionEndpoints";

    /// <summary>
    /// The shopper the token was issued to. Identity comes from the JWT only (its name claim), confirmed
    /// against the user store; null when the token names no existing user.
    /// </summary>
    public static async Task<Subscriber?> ResolveSubscriberAsync(ClaimsPrincipal principal, UserManager<ApplicationUser> userManager)
    {
        var userName = principal.Identity?.IsAuthenticated == true ? principal.Identity.Name : null;
        if (string.IsNullOrWhiteSpace(userName))
            return null;

        var user = await userManager.FindByNameAsync(userName);
        if (user?.UserName is null)
            return null;

        return new Subscriber(user.UserName, string.IsNullOrWhiteSpace(user.Email) ? user.UserName : user.Email);
    }

    /// <summary>
    /// One mapping from billing failure to HTTP status, applied identically by every subscription endpoint.
    /// Messages are caller-safe; provider and SDK internals are logged, never returned.
    /// </summary>
    public static IResult ToProblem(BillingException ex, HttpContext context)
    {
        var (status, title) = ex.Kind switch
        {
            BillingErrorKind.NotFound => (StatusCodes.Status404NotFound, "Not found"),
            BillingErrorKind.InvalidRequest => (StatusCodes.Status400BadRequest, "Invalid request"),
            BillingErrorKind.Conflict => (StatusCodes.Status409Conflict, "Conflict"),
            BillingErrorKind.Rejected => (StatusCodes.Status422UnprocessableEntity, "Rejected by the billing system"),
            BillingErrorKind.OutcomeUnknown => (StatusCodes.Status503ServiceUnavailable, "Outcome not confirmed"),
            _ when ex.ProviderStatusCode == StatusCodes.Status429TooManyRequests
                => (StatusCodes.Status503ServiceUnavailable, "Billing system busy"),
            _ => (StatusCodes.Status502BadGateway, "Billing system unavailable"),
        };

        if (status == StatusCodes.Status503ServiceUnavailable)
            context.Response.Headers.RetryAfter = "5";

        var extensions = new Dictionary<string, object?>
        {
            ["traceId"] = context.TraceIdentifier,
        };
        if (ex.Details.Count > 0)
            extensions["details"] = ex.Details;

        return Results.Problem(detail: ex.Message, statusCode: status, title: title, extensions: extensions);
    }

    /// <summary>
    /// Resolves the caller, runs the endpoint body and presents any billing failure through <see cref="ToProblem"/>.
    /// </summary>
    public static async Task<IResult> ExecuteAsync(HttpContext context, UserManager<ApplicationUser> userManager,
        Func<Subscriber, Task<IResult>> body)
    {
        var subscriber = await ResolveSubscriberAsync(context.User, userManager);
        if (subscriber is null)
            return Results.Problem(detail: "The token does not identify an existing user.",
                statusCode: StatusCodes.Status401Unauthorized, title: "Unauthorized");

        try
        {
            return await body(subscriber);
        }
        catch (BillingException ex)
        {
            return ToProblem(ex, context);
        }
    }
}
