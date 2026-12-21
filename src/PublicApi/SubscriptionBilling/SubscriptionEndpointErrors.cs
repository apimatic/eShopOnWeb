using System;
using Microsoft.AspNetCore.Http;
using Microsoft.eShopWeb.PublicApi.SubscriptionBilling.Maxio;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionBilling;

/// <summary>
/// Maps integration failures to stable HTTP responses without leaking provider details.
/// </summary>
internal static class SubscriptionEndpointErrors
{
    public static IResult FromException(Exception exception, ILogger logger, Guid correlationId)
    {
        switch (exception)
        {
            case SubscriptionAuthorizationException:
                return Results.Unauthorized();

            case SubscriptionValidationException validation:
                return Results.BadRequest(new
                {
                    errors = new[] { validation.Message },
                    correlationId
                });

            case OptionsValidationException options:
                logger.LogError(options, "Maxio configuration is invalid");
                return Results.Json(new
                {
                    errors = new[] { "Subscription billing is not configured." },
                    correlationId
                }, statusCode: StatusCodes.Status503ServiceUnavailable);

            case MaxioApiException maxio:
                logger.LogError(maxio, "Maxio request to {Path} failed with {StatusCode}", maxio.Path, (int)maxio.StatusCode);
                return Results.Json(new
                {
                    errors = new[] { "The billing provider could not complete the request." },
                    correlationId
                }, statusCode: StatusCodes.Status502BadGateway);

            default:
                throw exception;
        }
    }
}
