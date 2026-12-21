using System;
using System.Security.Claims;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;
using Microsoft.eShopWeb.PublicApi.Subscriptions.Maxio;

namespace Microsoft.eShopWeb.PublicApi.Subscriptions;

internal static class SubscriptionEndpointHelpers
{
    public static bool TryGetIdentity(HttpContext context, out string identity)
    {
        identity = context.User.FindFirst(ClaimTypes.Name)?.Value
            ?? context.User.FindFirst("name")?.Value
            ?? context.User.Identity?.Name
            ?? string.Empty;
        return !string.IsNullOrWhiteSpace(identity);
    }

    public static IResult MapException(Exception exception, ILogger logger, Guid correlationId)
    {
        switch (exception)
        {
            case SubscriptionServiceException serviceException:
                return Results.Problem(
                    title: "Subscription request could not be completed",
                    detail: $"{serviceException.Message} (correlation id: {correlationId})",
                    statusCode: serviceException.StatusCode);

            case MaxioConfigurationException configurationException:
                logger.LogError(configurationException, "Maxio integration is not configured (correlation id: {CorrelationId})", correlationId);
                return Results.Problem(
                    title: "Subscription billing is unavailable",
                    detail: $"{configurationException.Message} (correlation id: {correlationId})",
                    statusCode: StatusCodes.Status503ServiceUnavailable);

            case MaxioApiException apiException:
                logger.LogError(apiException, "Maxio API call failed (correlation id: {CorrelationId}). Response: {Response}",
                    correlationId, Truncate(apiException.ResponseBody));
                return Results.Problem(
                    title: "Billing provider error",
                    detail: $"{apiException.Message} (correlation id: {correlationId})",
                    statusCode: StatusCodes.Status502BadGateway);

            default:
                logger.LogError(exception, "Subscription request failed (correlation id: {CorrelationId})", correlationId);
                return Results.Problem(
                    title: "Subscription request failed",
                    detail: $"An unexpected error occurred (correlation id: {correlationId})",
                    statusCode: StatusCodes.Status500InternalServerError);
        }
    }

    private static string Truncate(string? value, int maxLength = 2048)
    {
        if (string.IsNullOrEmpty(value))
        {
            return string.Empty;
        }

        return value.Length <= maxLength ? value : value[..maxLength] + "...";
    }
}
