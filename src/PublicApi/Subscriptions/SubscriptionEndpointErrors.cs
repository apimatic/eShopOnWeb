using System;
using System.Net;
using Microsoft.AspNetCore.Http;

namespace Microsoft.eShopWeb.PublicApi.Subscriptions;

/// <summary>Maps integration errors to useful HTTP responses for subscription endpoints.</summary>
internal static class SubscriptionEndpointErrors
{
    public static IResult Map(Exception exception)
    {
        switch (exception)
        {
            case SubscriptionPlanNotFoundException notFound:
                return Results.NotFound(new { error = notFound.Message });
            case SubscriptionPlanUnavailableException unavailable:
                return Results.BadRequest(new { error = unavailable.Message });
            case MaxioApiException maxio when maxio.StatusCode is HttpStatusCode.BadRequest or HttpStatusCode.UnprocessableEntity:
                return Results.BadRequest(new { error = maxio.Message });
            case MaxioApiException maxio when maxio.StatusCode == HttpStatusCode.NotFound:
                return Results.NotFound(new { error = maxio.Message });
            case MaxioApiException maxio:
                return Results.Json(new { error = maxio.Message }, statusCode: 502);
            case InvalidOperationException invalidOperation:
                return Results.Json(new { error = invalidOperation.Message }, statusCode: 503);
            default:
                throw exception;
        }
    }
}
