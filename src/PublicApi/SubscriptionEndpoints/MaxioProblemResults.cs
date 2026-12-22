using Microsoft.AspNetCore.Http;
using Microsoft.eShopWeb.Infrastructure.Services.Maxio;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

internal static class MaxioProblemResults
{
    /// <summary>
    /// Maps a Maxio API failure onto an HTTP result: validation failures (422) become 400,
    /// not-found stays 404, and anything else surfaces as 502 (the billing system is the
    /// upstream dependency).
    /// </summary>
    public static IResult FromMaxioException(MaxioApiException exception)
    {
        var statusCode = exception.StatusCode switch
        {
            422 => StatusCodes.Status400BadRequest,
            404 => StatusCodes.Status404NotFound,
            _ => StatusCodes.Status502BadGateway
        };

        return Results.Problem(
            detail: exception.Message,
            title: "Maxio billing request failed",
            statusCode: statusCode);
    }
}