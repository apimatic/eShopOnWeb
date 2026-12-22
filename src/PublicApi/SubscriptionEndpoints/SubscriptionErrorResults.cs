using System.Net;
using BlazorShared.Models;
using Microsoft.AspNetCore.Http;
using Microsoft.eShopWeb.Infrastructure.Maxio;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

/// <summary>
/// Maps <see cref="MaxioApiException"/> onto HTTP results, keeping the error shape
/// consistent with the rest of the PublicApi (ErrorDetails via ExceptionMiddleware).
/// </summary>
public static class SubscriptionErrorResults
{
    public static IResult From(MaxioApiException exception)
    {
        if (exception.StatusCode == HttpStatusCode.NotFound)
        {
            return Results.Json(new ErrorDetails
            {
                StatusCode = StatusCodes.Status404NotFound,
                Message = exception.Message,
            }, statusCode: StatusCodes.Status404NotFound);
        }

        if ((int)exception.StatusCode >= 400 && (int)exception.StatusCode < 500)
        {
            return Results.Json(new ErrorDetails
            {
                StatusCode = StatusCodes.Status400BadRequest,
                Message = exception.Message,
            }, statusCode: StatusCodes.Status400BadRequest);
        }

        // Upstream (Maxio) server failure: surface as 502 rather than pretending the
        // request itself was invalid.
        return Results.Json(new ErrorDetails
        {
            StatusCode = StatusCodes.Status502BadGateway,
            Message = exception.Message,
        }, statusCode: StatusCodes.Status502BadGateway);
    }
}