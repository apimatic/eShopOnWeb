using System;
using System.Linq;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionBilling;

internal static class SubscriptionErrorHandler
{
    public static IResult Handle(Exception ex, ILogger logger)
    {
        switch (ex)
        {
            case UnauthorizedAccessException:
                return Results.Unauthorized();

            case ArgumentException validation:
                return Results.BadRequest(new { error = validation.Message });

            case MaxioNotConfiguredException notConfigured:
                logger.LogError(notConfigured, "Subscription billing cannot be served because configuration is missing.");
                return Results.Problem(
                    title: "Subscription billing is not configured",
                    statusCode: StatusCodes.Status503ServiceUnavailable);

            case MaxioApiException api:
                logger.LogError(api, "Maxio API call failed ({StatusCode}) at {Path}.", (int)api.StatusCode, api.Path);
                return Results.Problem(
                    title: "Billing provider error",
                    detail: string.Join("; ", api.Errors.Take(3)),
                    statusCode: StatusCodes.Status502BadGateway);

            default:
                logger.LogError(ex, "Unexpected error while serving a subscription request.");
                return Results.Problem(title: "Unexpected error", statusCode: StatusCodes.Status500InternalServerError);
        }
    }
}
