using System;
using System.Net;
using Microsoft.AspNetCore.Http;

namespace Microsoft.eShopWeb.PublicApi.Subscriptions;

public static class SubscriptionApiResults
{
    public static bool CanHandle(Exception exception)
    {
        return exception is MaxioConfigurationException
            or SubscriptionPlanNotFoundException
            or MaxioApiException;
    }

    public static IResult FromException(Exception exception)
    {
        return exception switch
        {
            MaxioConfigurationException configurationException => Results.Problem(
                statusCode: StatusCodes.Status503ServiceUnavailable,
                title: "Maxio billing is not configured.",
                detail: configurationException.Message),
            SubscriptionPlanNotFoundException notFoundException => Results.Problem(
                statusCode: StatusCodes.Status404NotFound,
                title: "Subscription plan not found.",
                detail: notFoundException.Message),
            MaxioApiException apiException when apiException.StatusCode == HttpStatusCode.UnprocessableEntity => Results.Problem(
                statusCode: StatusCodes.Status422UnprocessableEntity,
                title: "Maxio rejected the subscription request.",
                detail: apiException.Message),
            MaxioApiException apiException when apiException.StatusCode == HttpStatusCode.Conflict => Results.Problem(
                statusCode: StatusCodes.Status409Conflict,
                title: "Subscription request conflict.",
                detail: apiException.Message),
            MaxioApiException apiException => Results.Problem(
                statusCode: StatusCodes.Status502BadGateway,
                title: "Maxio Billing API request failed.",
                detail: apiException.Message),
            _ => Results.Problem(
                statusCode: StatusCodes.Status500InternalServerError,
                title: "Unexpected subscription error.",
                detail: exception.Message)
        };
    }
}
