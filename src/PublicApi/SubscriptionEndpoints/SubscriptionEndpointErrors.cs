using System;
using Microsoft.AspNetCore.Http;
using Microsoft.eShopWeb.ApplicationCore.Billing;
using Microsoft.eShopWeb.Infrastructure.Maxio;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

internal static class SubscriptionEndpointErrors
{
    public static IResult Map(Exception exception)
    {
        return exception switch
        {
            SubscriptionPlanNotFoundException => Results.NotFound(new { error = exception.Message }),
            ArgumentException => Results.BadRequest(new { error = exception.Message }),
            MaxioApiException maxioException => Results.Problem(
                title: "Maxio billing error",
                detail: maxioException.Message,
                statusCode: StatusCodes.Status502BadGateway),
            InvalidOperationException => Results.Problem(
                title: "Billing configuration error",
                detail: exception.Message,
                statusCode: StatusCodes.Status500InternalServerError),
            _ => Results.Problem(
                title: "Unexpected billing error",
                detail: exception.Message,
                statusCode: StatusCodes.Status500InternalServerError)
        };
    }

    public static bool IsHandled(Exception exception)
    {
        return exception is SubscriptionPlanNotFoundException
            or ArgumentException
            or MaxioApiException
            or InvalidOperationException;
    }
}
