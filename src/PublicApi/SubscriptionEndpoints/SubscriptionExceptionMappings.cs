using System;
using Microsoft.AspNetCore.Http;
using Microsoft.eShopWeb.PublicApi.Maxio;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

/// <summary>
/// Maps subscription-capability exceptions to appropriate HTTP results so callers get
/// meaningful status codes instead of a blanket 500.
/// </summary>
public static class SubscriptionExceptionMappings
{
    public static IResult ToResult(Exception exception) => exception switch
    {
        UnauthenticatedException => Results.Unauthorized(),
        SubscriptionPlanNotFoundException notFound => Results.NotFound(new { error = notFound.Message, notFound.ProductHandle }),
        MaxioApiException maxio => MapMaxio(maxio),
        InvalidOperationException config => Results.Problem(
            detail: config.Message,
            statusCode: StatusCodes.Status500InternalServerError,
            title: "Subscription billing is not configured"),
        _ => Results.Problem(
            detail: exception.Message,
            statusCode: StatusCodes.Status500InternalServerError,
            title: "Subscription request failed")
    };

    private static IResult MapMaxio(MaxioApiException exception)
    {
        return exception.StatusCode switch
        {
            System.Net.HttpStatusCode.NotFound =>
                Results.NotFound(new { error = "The requested resource was not found in Maxio.", detail = exception.Message }),
            System.Net.HttpStatusCode.Unauthorized or System.Net.HttpStatusCode.Forbidden =>
                Results.StatusCode(StatusCodes.Status502BadGateway),
            System.Net.HttpStatusCode.UnprocessableEntity =>
                Results.UnprocessableEntity(new { error = exception.Message, errors = exception.Errors }),
            (System.Net.HttpStatusCode)429 =>
                Results.StatusCode(StatusCodes.Status429TooManyRequests),
            _ => Results.Problem(
                detail: exception.Message,
                statusCode: StatusCodes.Status502BadGateway,
                title: "Maxio Billing API error")
        };
    }
}