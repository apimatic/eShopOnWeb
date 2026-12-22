using System.Net;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.eShopWeb.PublicApi.Maxio;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

/// <summary>
/// Maps <see cref="MaxioApiException"/> failures to appropriate HTTP responses,
/// translating upstream (Maxio) errors instead of flattening everything to 500.
/// </summary>
internal static class MaxioErrorResults
{
    public static IResult From(MaxioApiException exception)
    {
        var detail = exception.Errors.Count > 0 ? string.Join("; ", exception.Errors) : exception.Message;

        return exception.StatusCode switch
        {
            HttpStatusCode.Unauthorized => Problem(
                StatusCodes.Status401Unauthorized,
                "Maxio authentication failed",
                "The configured Maxio API credentials were rejected. Check Maxio:ApiKey."),
            HttpStatusCode.Forbidden => Problem(
                StatusCodes.Status403Forbidden,
                "Maxio access denied",
                "The configured Maxio credentials are not allowed to perform this operation."),
            HttpStatusCode.NotFound => Problem(
                StatusCodes.Status404NotFound,
                "Maxio resource not found",
                detail),
            HttpStatusCode.Conflict => Problem(
                StatusCodes.Status409Conflict,
                "Maxio conflict",
                detail),
            HttpStatusCode.UnprocessableEntity => Problem(
                422,
                "Maxio rejected the request",
                detail),
            _ => Problem(
                StatusCodes.Status502BadGateway,
                "Maxio billing error",
                "The Maxio Billing API returned an unexpected error. See server logs for details.")
        };
    }

    internal static IResult Problem(int statusCode, string title, string detail)
    {
        return Results.Problem(new ProblemDetails
        {
            Status = statusCode,
            Title = title,
            Detail = detail
        });
    }
}