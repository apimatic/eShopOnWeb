using System;
using System.Collections.Generic;
using System.Net;
using Microsoft.AspNetCore.Http;

namespace Microsoft.eShopWeb.PublicApi.Subscriptions;

public sealed class SubscriptionErrorResponse
{
    public int StatusCode { get; set; }
    public string Message { get; set; } = string.Empty;
    public Guid CorrelationId { get; set; }
    public string? Code { get; set; }
    public List<string> Errors { get; set; } = new();
}

public static class SubscriptionEndpointResults
{
    public static IResult FromException(SubscriptionBillingException exception, Guid correlationId)
    {
        var statusCode = exception.Kind switch
        {
            SubscriptionFailureKind.Validation => StatusCodes.Status400BadRequest,
            SubscriptionFailureKind.Conflict => StatusCodes.Status409Conflict,
            SubscriptionFailureKind.NotFound => StatusCodes.Status404NotFound,
            SubscriptionFailureKind.ProviderRejected => StatusCodes.Status422UnprocessableEntity,
            SubscriptionFailureKind.Configuration => StatusCodes.Status502BadGateway,
            SubscriptionFailureKind.ProviderUnavailable when exception.ProviderStatusCode == HttpStatusCode.TooManyRequests =>
                StatusCodes.Status503ServiceUnavailable,
            SubscriptionFailureKind.ProviderUnavailable => StatusCodes.Status502BadGateway,
            SubscriptionFailureKind.UnknownOutcome => StatusCodes.Status503ServiceUnavailable,
            SubscriptionFailureKind.Timeout => StatusCodes.Status504GatewayTimeout,
            _ => StatusCodes.Status500InternalServerError
        };

        return Results.Json(
            new SubscriptionErrorResponse
            {
                StatusCode = statusCode,
                Message = exception.Message,
                CorrelationId = correlationId,
                Code = exception.Kind.ToString(),
                Errors = new List<string>(exception.Errors)
            },
            statusCode: statusCode);
    }
}
