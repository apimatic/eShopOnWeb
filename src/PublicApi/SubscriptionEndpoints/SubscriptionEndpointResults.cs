using System;
using System.Net;
using Microsoft.AspNetCore.Http;
using Microsoft.eShopWeb.PublicApi.Subscriptions;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

internal static class SubscriptionEndpointResults
{
    public static IResult FromException(SubscriptionBillingException exception)
    {
        return Results.Json(
            new
            {
                statusCode = exception.StatusCode,
                message = exception.Message,
                errors = exception.Errors
            },
            statusCode: exception.StatusCode);
    }

    public static IResult Unauthorized()
    {
        return Results.Json(
            new
            {
                statusCode = (int)HttpStatusCode.Unauthorized,
                message = "The authenticated user could not be determined.",
                errors = Array.Empty<string>()
            },
            statusCode: (int)HttpStatusCode.Unauthorized);
    }
}
