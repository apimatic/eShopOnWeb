using BlazorShared.Models;
using Microsoft.AspNetCore.Http;
using Microsoft.eShopWeb.ApplicationCore.Exceptions;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

/// <summary>
/// One ladder, applied identically at every subscription endpoint, converting service
/// failures into HTTP results: provider 4xx that the caller can act on passes through with
/// the same status; provider credential/quota faults and transport, 5xx and unknown-outcome
/// faults become 5xx (the caller did nothing wrong and cannot fix them); the message stays
/// caller-safe. The body shape matches ExceptionMiddleware's ErrorDetails.
/// </summary>
internal static class SubscriptionErrorResults
{
    public static IResult From(MaxioSubscriptionException ex)
    {
        var statusCode = ex.StatusCode switch
        {
            // Our credentials or quota — never the caller's fault.
            401 or 403 => StatusCodes.Status502BadGateway,
            429 => StatusCodes.Status503ServiceUnavailable,

            // The provider rejected the caller's request — hand back the same status so they can act on it.
            >= 400 and < 500 => ex.StatusCode.Value,

            // Transport failures, provider 5xx, unsettled unknown outcomes — no meaningful caller status.
            _ => StatusCodes.Status502BadGateway
        };

        return Results.Json(
            new ErrorDetails { StatusCode = statusCode, Message = ex.Message },
            statusCode: statusCode);
    }

    public static IResult NotFound(string message) => Results.Json(
        new ErrorDetails { StatusCode = StatusCodes.Status404NotFound, Message = message },
        statusCode: StatusCodes.Status404NotFound);
}