using System;
using System.Net;
using Microsoft.AspNetCore.Http;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

internal static class SubscriptionErrorResults
{
    public static IResult From(Exception exception)
    {
        int statusCode = exception switch
        {
            MaxioApiException maxio => Map(maxio.StatusCode),
            SubscriptionPlanNotFoundException => 404,
            SubscriptionPlanUnavailableException => 400,
            ArgumentException => 400,
            _ => 500
        };

        return Results.Problem(
            title: "Subscription request failed",
            detail: exception.Message,
            statusCode: statusCode);
    }

    private static int Map(HttpStatusCode statusCode) => statusCode switch
    {
        HttpStatusCode.BadRequest or HttpStatusCode.UnprocessableEntity => 400,
        HttpStatusCode.NotFound => 404,
        HttpStatusCode.Conflict => 409,
        HttpStatusCode.TooManyRequests or HttpStatusCode.ServiceUnavailable => 503,
        _ => 502
    };
}
