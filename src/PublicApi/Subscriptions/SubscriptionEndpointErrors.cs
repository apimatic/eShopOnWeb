using System;
using Microsoft.AspNetCore.Http;
using Microsoft.eShopWeb.PublicApi.Maxio;

namespace Microsoft.eShopWeb.PublicApi.Subscriptions;

internal static class SubscriptionEndpointErrors
{
    public static IResult FromException(Exception exception) => exception switch
    {
        SubscriptionPlanNotFoundException => Results.Problem(
            title: "Plan not found", detail: exception.Message, statusCode: StatusCodes.Status404NotFound),
        ArgumentException => Results.Problem(
            title: "Invalid request", detail: exception.Message, statusCode: StatusCodes.Status400BadRequest),
        MaxioCatalogException => Results.Problem(
            title: "Billing catalog unavailable", detail: exception.Message, statusCode: StatusCodes.Status502BadGateway),
        MaxioApiException => Results.Problem(
            title: "Billing provider error", detail: exception.Message, statusCode: StatusCodes.Status502BadGateway),
        _ => Results.Problem(title: "Subscription error", statusCode: StatusCodes.Status500InternalServerError)
    };
}
