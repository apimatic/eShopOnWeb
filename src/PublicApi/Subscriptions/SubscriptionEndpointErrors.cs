using System;
using System.Linq;
using System.Net;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;
using Microsoft.eShopWeb.PublicApi.Subscriptions.Maxio;

namespace Microsoft.eShopWeb.PublicApi.Subscriptions;

internal static class SubscriptionEndpointErrors
{
    internal static IResult ToResult(Exception exception, ILogger logger, string operation)
    {
        switch (exception)
        {
            case UnauthorizedAccessException:
                return Results.Unauthorized();

            case PlanNotFoundException notFound:
                return Results.Problem(
                    title: "Subscription plan not found",
                    detail: notFound.Message,
                    statusCode: StatusCodes.Status404NotFound);

            case SubscriptionConflictException conflict:
                return Results.Problem(
                    title: "Subscription request conflict",
                    detail: conflict.Message,
                    statusCode: StatusCodes.Status409Conflict);

            case MaxioApiException maxio:
                return Results.Problem(
                    title: "Maxio billing request failed",
                    detail: string.Join("; ", maxio.Errors.Take(3)),
                    statusCode: ToHttpStatus(maxio.StatusCode));

            case ArgumentException argument:
                return Results.Problem(
                    title: "Invalid subscription request",
                    detail: argument.Message,
                    statusCode: StatusCodes.Status400BadRequest);

            default:
                logger.LogError(exception, "{Operation} failed unexpectedly.", operation);
                return Results.Problem(
                    title: "Subscription operation failed",
                    statusCode: StatusCodes.Status500InternalServerError);
        }
    }

    private static int ToHttpStatus(HttpStatusCode statusCode) => statusCode switch
    {
        HttpStatusCode.NotFound => StatusCodes.Status404NotFound,
        HttpStatusCode.BadRequest or HttpStatusCode.UnprocessableEntity => StatusCodes.Status400BadRequest,
        HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden => StatusCodes.Status502BadGateway,
        HttpStatusCode.Conflict => StatusCodes.Status409Conflict,
        HttpStatusCode.TooManyRequests => StatusCodes.Status503ServiceUnavailable,
        _ when (int)statusCode >= 500 => StatusCodes.Status502BadGateway,
        _ => StatusCodes.Status400BadRequest
    };
}
