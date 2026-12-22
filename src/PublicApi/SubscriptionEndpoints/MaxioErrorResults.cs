using System.Net;
using Microsoft.AspNetCore.Http;
using Microsoft.eShopWeb.Infrastructure.Maxio;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

/// <summary>
/// Maps <see cref="MaxioApiException"/> failures onto HTTP results so upstream
/// Maxio errors surface as meaningful client/server responses instead of a
/// generic 500.
/// </summary>
internal static class MaxioErrorResults
{
    public static IResult From(MaxioApiException exception)
    {
        var statusCode = exception.StatusCode switch
        {
            (int)HttpStatusCode.NotFound => StatusCodes.Status404NotFound,
            (int)HttpStatusCode.UnprocessableEntity => StatusCodes.Status400BadRequest,
            (int)HttpStatusCode.BadRequest => StatusCodes.Status400BadRequest,
            _ => StatusCodes.Status502BadGateway
        };

        return Results.Problem(
            detail: string.Join(" ", exception.Errors),
            title: "Maxio billing error",
            statusCode: statusCode);
    }
}