using System;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.PublicApi.Maxio;

internal static class SubscriptionErrorResult
{
    public static IResult From(Exception exception) => exception switch
    {
        UnauthorizedAccessException => Results.Unauthorized(),
        PlanNotFoundException notFound => Results.Problem(
            statusCode: StatusCodes.Status404NotFound,
            title: "Unknown subscription plan",
            detail: notFound.Message),
        OptionsValidationException configuration => Results.Problem(
            statusCode: StatusCodes.Status503ServiceUnavailable,
            title: "Subscription billing is not configured",
            detail: string.Join("; ", configuration.Failures)),
        MaxioApiException provider => Results.Problem(
            statusCode: StatusCodes.Status502BadGateway,
            title: "Billing provider request failed",
            detail: provider.ResponseBody),
        InvalidOperationException invalid => Results.Problem(
            statusCode: StatusCodes.Status503ServiceUnavailable,
            title: "Subscription billing is unavailable",
            detail: invalid.Message),
        _ => Results.Problem(
            statusCode: StatusCodes.Status500InternalServerError,
            title: "Subscription request failed")
    };
}
