using System;
using System.Net;
using System.Net.Http;
using System.Threading.Tasks;
using BlazorShared.Models;
using Microsoft.AspNetCore.Http;
using Microsoft.eShopWeb.Infrastructure.Maxio;

namespace Microsoft.eShopWeb.PublicApi.Subscriptions;

/// <summary>
/// Translates billing-system failures into gateway-appropriate HTTP responses instead of
/// exposing stack traces or returning a misleading 200.
/// </summary>
public static class SubscriptionErrorResult
{
    public static IResult From(Exception exception)
    {
        var (status, message) = exception switch
        {
            MaxioApiException maxio => (MapStatus(maxio.StatusCode), maxio.Message),
            InvalidOperationException invalid => (HttpStatusCode.ServiceUnavailable, invalid.Message),
            HttpRequestException request => (HttpStatusCode.GatewayTimeout, "The billing system could not be reached: " + request.Message),
            TaskCanceledException timeout => (HttpStatusCode.GatewayTimeout, "The billing system did not respond in time."),
            _ => (HttpStatusCode.InternalServerError, exception.Message)
        };

        return Results.Json(new ErrorDetails
        {
            StatusCode = (int)status,
            Message = message
        }, statusCode: (int)status);
    }

    private static HttpStatusCode MapStatus(HttpStatusCode status) => status switch
    {
        HttpStatusCode.NotFound => HttpStatusCode.NotFound,
        HttpStatusCode.Conflict => HttpStatusCode.Conflict,
        _ => HttpStatusCode.BadGateway
    };
}
