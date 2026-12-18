using System.Collections.Generic;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.eShopWeb.ApplicationCore.Billing;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

internal static class SubscriptionEndpointResults
{
    public static ObjectResult Problem(MaxioApiException exception)
    {
        var statusCode = exception.StatusCode switch
        {
            StatusCodes.Status400BadRequest => StatusCodes.Status400BadRequest,
            StatusCodes.Status404NotFound => StatusCodes.Status404NotFound,
            StatusCodes.Status422UnprocessableEntity => StatusCodes.Status422UnprocessableEntity,
            StatusCodes.Status429TooManyRequests => StatusCodes.Status503ServiceUnavailable,
            _ => StatusCodes.Status502BadGateway
        };

        var problem = new ProblemDetails
        {
            Title = "Maxio billing request failed",
            Detail = exception.Message,
            Status = statusCode
        };

        if (exception.Errors.Count > 0)
        {
            problem.Extensions["errors"] = exception.Errors;
        }

        return new ObjectResult(problem)
        {
            StatusCode = statusCode,
            ContentTypes = { "application/problem+json" }
        };
    }
}
