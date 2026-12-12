using System;
using Microsoft.AspNetCore.Http;
using Microsoft.eShopWeb.ApplicationCore.Billing;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

/// <summary>
/// The single mapping from a billing failure to the HTTP answer every subscription endpoint gives.
/// Caller's fault → 4xx; our configuration or the provider → 5xx. Messages are caller-safe.
/// </summary>
public static class BillingResults
{
    public static int StatusCodeFor(BillingFailureKind kind) => kind switch
    {
        BillingFailureKind.PlanNotOffered => StatusCodes.Status400BadRequest,
        BillingFailureKind.AlreadySubscribedToOtherPlan => StatusCodes.Status409Conflict,
        BillingFailureKind.Rejected => StatusCodes.Status422UnprocessableEntity,
        BillingFailureKind.Unavailable => StatusCodes.Status503ServiceUnavailable,
        BillingFailureKind.Misconfigured => StatusCodes.Status502BadGateway,
        BillingFailureKind.InvalidResponse => StatusCodes.Status502BadGateway,
        _ => StatusCodes.Status500InternalServerError,
    };

    public static IResult From(BillingException ex, HttpContext context)
    {
        var status = StatusCodeFor(ex.Kind);
        if (ex.Kind == BillingFailureKind.Unavailable)
        {
            context.Response.Headers.RetryAfter = "5";
        }

        return Results.Json(new BillingErrorResponse
        {
            StatusCode = status,
            Message = ex.Message,
            Errors = ex.Errors,
            ExistingSubscription = ex.ExistingSubscription is null ? null : SubscriptionDto.From(ex.ExistingSubscription),
        }, statusCode: status);
    }

    public static IResult BadRequest(string message) =>
        Results.Json(new BillingErrorResponse { StatusCode = StatusCodes.Status400BadRequest, Message = message, Errors = Array.Empty<string>() },
            statusCode: StatusCodes.Status400BadRequest);
}
