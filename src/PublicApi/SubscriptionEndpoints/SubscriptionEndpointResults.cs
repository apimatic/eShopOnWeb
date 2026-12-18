using System;
using BlazorShared.Models;
using Microsoft.AspNetCore.Http;
using Microsoft.eShopWeb.Infrastructure.Maxio;
using Microsoft.Extensions.Logging;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

internal static class SubscriptionEndpointResults
{
    public static bool TryMap(Exception exception, ILogger logger, out IResult result)
    {
        switch (exception)
        {
            case MaxioPlanNotFoundException planNotFound:
                result = Error(404, planNotFound.Message);
                return true;

            case MaxioConfigurationException configuration:
                logger.LogError(configuration, "Subscription billing is not configured.");
                result = Error(503, configuration.Message);
                return true;

            case MaxioApiException apiException:
                logger.LogWarning(
                    apiException,
                    "Maxio API request failed with status {StatusCode}.",
                    apiException.StatusCode);
                result = Error(apiException.StatusCode == 422 ? 400 : 502, apiException.Message);
                return true;

            case ArgumentException argumentException:
                result = Error(400, argumentException.Message);
                return true;

            default:
                result = Results.Empty;
                return false;
        }
    }

    public static IResult Error(int statusCode, string message)
    {
        return Results.Json(
            new ErrorDetails
            {
                StatusCode = statusCode,
                Message = message
            },
            statusCode: statusCode);
    }
}
