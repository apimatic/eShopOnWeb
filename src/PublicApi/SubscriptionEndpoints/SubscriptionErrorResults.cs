using System.Net;
using BlazorShared.Models;
using Microsoft.AspNetCore.Http;
using Microsoft.eShopWeb.Infrastructure.Billing.Maxio;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

/// <summary>
/// Maps Maxio API failures (per the Maxio OpenAPI error models) onto HTTP results,
/// so billing-system problems surface with meaningful status codes instead of 500s.
/// </summary>
internal static class SubscriptionErrorResults
{
    public static IResult FromMaxioException(MaxioApiException exception)
    {
        var statusCode = (int)exception.StatusCode;
        var details = new ErrorDetails
        {
            StatusCode = statusCode,
            Message = exception.Message
        };

        return exception.StatusCode switch
        {
            HttpStatusCode.BadRequest => Results.BadRequest(details),
            HttpStatusCode.Unauthorized => Results.Unauthorized(),
            HttpStatusCode.Forbidden => Results.StatusCode(StatusCodes.Status403Forbidden),
            HttpStatusCode.NotFound => Results.NotFound(details),
            HttpStatusCode.Conflict => Results.Conflict(details),
            (HttpStatusCode)422 => Results.UnprocessableEntity(details),
            (HttpStatusCode)429 => Results.StatusCode(StatusCodes.Status429TooManyRequests),
            _ => Results.Json(details, statusCode: statusCode)
        };
    }
}