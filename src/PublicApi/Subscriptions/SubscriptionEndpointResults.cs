using System;
using System.Net;
using System.Net.Http;
using System.Threading;
using Microsoft.AspNetCore.Http;

namespace Microsoft.eShopWeb.PublicApi.Subscriptions;

internal static class SubscriptionEndpointResults
{
    public static IResult FromException(Exception exception, CancellationToken cancellationToken)
    {
        if (exception is SubscriptionInProgressException)
        {
            return Results.Problem(
                statusCode: StatusCodes.Status409Conflict,
                title: "A subscription request for this plan is already being processed.");
        }

        if (exception is SubscriptionPaymentMethodRequiredException)
        {
            return Results.Problem(
                statusCode: StatusCodes.Status409Conflict,
                title: "This plan requires a payment method that is not collected by this endpoint.");
        }

        if (exception is MaxioApiException maxioException)
        {
            var statusCode = maxioException.StatusCode == HttpStatusCode.TooManyRequests || (int)maxioException.StatusCode >= 500
                ? StatusCodes.Status503ServiceUnavailable
                : StatusCodes.Status502BadGateway;
            return Results.Problem(statusCode: statusCode, title: "Maxio Billing could not complete the request.");
        }

        if (exception is HttpRequestException || exception is InvalidOperationException ||
            exception is OperationCanceledException && !cancellationToken.IsCancellationRequested)
        {
            return Results.Problem(statusCode: StatusCodes.Status503ServiceUnavailable, title: "Subscription billing is temporarily unavailable.");
        }

        return Results.Problem(statusCode: StatusCodes.Status500InternalServerError, title: "The subscription request could not be completed.");
    }
}
