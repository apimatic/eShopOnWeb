using System;
using System.Net;
using System.Net.Http;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;
using Microsoft.eShopWeb.PublicApi.Maxio;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

internal static class SubscriptionEndpointResults
{
    public static IResult FromException(Exception exception, ILogger logger)
    {
        if (exception is not SubscriptionPlanNotFoundException and
            not SubscriptionPaymentMethodRequiredException and
            not SubscriptionConflictException and
            not ArgumentException)
        {
            logger.LogError(exception, "Subscription billing request failed.");
        }

        return exception switch
        {
            SubscriptionPlanNotFoundException => Results.Problem(
                statusCode: StatusCodes.Status404NotFound,
                title: "Subscription plan not found."),
            SubscriptionPaymentMethodRequiredException => Results.Problem(
                statusCode: StatusCodes.Status409Conflict,
                title: "This plan requires a payment method that is not available in this flow."),
            SubscriptionConflictException conflict => Results.Problem(
                statusCode: StatusCodes.Status409Conflict,
                title: conflict.Message),
            ArgumentException => Results.Problem(
                statusCode: StatusCodes.Status400BadRequest,
                title: "The subscription request is invalid."),
            MaxioApiException maxio when maxio.StatusCode == HttpStatusCode.UnprocessableEntity => Results.Problem(
                statusCode: StatusCodes.Status422UnprocessableEntity,
                title: "Maxio could not process the subscription request."),
            MaxioApiException => Results.Problem(
                statusCode: StatusCodes.Status502BadGateway,
                title: "Maxio Advanced Billing returned an error."),
            TaskCanceledException => Results.Problem(
                statusCode: StatusCodes.Status504GatewayTimeout,
                title: "Maxio Advanced Billing did not respond in time."),
            HttpRequestException => Results.Problem(
                statusCode: StatusCodes.Status502BadGateway,
                title: "Maxio Advanced Billing could not be reached."),
            _ => Results.Problem(
                statusCode: StatusCodes.Status503ServiceUnavailable,
                title: "Subscription billing is not currently available.")
        };
    }
}
