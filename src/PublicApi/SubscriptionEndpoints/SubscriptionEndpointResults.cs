using System;
using System.Net;
using Microsoft.AspNetCore.Http;
using Microsoft.eShopWeb.Infrastructure.Maxio;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

internal static class SubscriptionEndpointResults
{
    public static IResult FromMaxioException(MaxioApiException exception)
    {
        var statusCode = exception.StatusCode switch
        {
            HttpStatusCode.NotFound => StatusCodes.Status404NotFound,
            HttpStatusCode.UnprocessableEntity => StatusCodes.Status422UnprocessableEntity,
            (HttpStatusCode)429 => StatusCodes.Status503ServiceUnavailable,
            _ => StatusCodes.Status502BadGateway
        };

        return Results.Json(new
        {
            error = "Maxio billing request failed.",
            detail = exception.Message,
            errors = exception.Errors
        }, statusCode: statusCode);
    }

    public static IResult FromConfigurationError(InvalidOperationException exception)
    {
        return Results.Json(new
        {
            error = "Maxio billing is not configured.",
            detail = exception.Message
        }, statusCode: StatusCodes.Status500InternalServerError);
    }
}
