using System;
using System.Net;
using System.Runtime.ExceptionServices;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;

namespace Microsoft.eShopWeb.PublicApi.Subscriptions;

public sealed record SubscriptionErrorResponse(Guid CorrelationId, string Message);

/// <summary>Translates billing failures into HTTP responses without leaking provider details.</summary>
public static class SubscriptionErrorResult
{
    public static IResult Create(Exception exception, ILogger logger, Guid correlationId)
    {
        switch (exception)
        {
            case PlanNotFoundException:
                return Results.NotFound(new SubscriptionErrorResponse(correlationId, exception.Message));

            case SubscriptionConflictException:
                return Results.Conflict(new SubscriptionErrorResponse(correlationId, exception.Message));

            case UnauthorizedAccessException:
                return Results.Unauthorized();

            case MaxioApiException maxio:
                logger.LogError(maxio, "Maxio request failed ({Status}) for {Path}", maxio.StatusCode, maxio.Path);
                var unavailable = maxio.StatusCode == HttpStatusCode.TooManyRequests || (int)maxio.StatusCode >= 500;
                return Results.Json(
                    new SubscriptionErrorResponse(
                        correlationId,
                        unavailable
                            ? "The billing provider is temporarily unavailable. Please try again shortly."
                            : "The billing provider rejected the request."),
                    statusCode: unavailable ? StatusCodes.Status503ServiceUnavailable : StatusCodes.Status502BadGateway);

            default:
                ExceptionDispatchInfo.Capture(exception).Throw();
                throw exception;
        }
    }
}
