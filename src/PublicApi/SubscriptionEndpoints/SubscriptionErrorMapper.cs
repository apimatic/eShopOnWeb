using System;
using Microsoft.AspNetCore.Http;
using Microsoft.eShopWeb.Infrastructure.Billing;
using Microsoft.Extensions.Logging;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

/// <summary>
/// Maps billing flow exceptions onto HTTP results. Exceptions that are not handled
/// here bubble up to the shared <see cref="Middleware.ExceptionMiddleware"/>.
/// </summary>
internal static class SubscriptionErrorMapper
{
    public static IResult? Map(Exception exception, ILogger logger)
    {
        switch (exception)
        {
            case BillingCallerNotFoundException callerNotFound:
                logger.LogWarning(callerNotFound, "Subscription request could not resolve the authenticated caller.");
                return Results.Problem(
                    statusCode: StatusCodes.Status401Unauthorized,
                    title: "Unauthorized",
                    detail: callerNotFound.Message);

            case BillingPlanSelectionException planSelection:
                logger.LogWarning(planSelection, "Subscription plan selection failed: {Message}", planSelection.Message);
                return Results.Problem(
                    statusCode: StatusCodes.Status400BadRequest,
                    title: "Invalid plan",
                    detail: planSelection.Message);

            case BillingConfigurationException configuration:
                logger.LogError(configuration, "Subscription billing is misconfigured.");
                return Results.Problem(
                    statusCode: StatusCodes.Status500InternalServerError,
                    title: "Billing misconfiguration",
                    detail: configuration.Message);

            case MaxioApiException maxio:
                return MapMaxio(maxio, logger);

            default:
                return null;
        }
    }

    private static IResult MapMaxio(MaxioApiException exception, ILogger logger)
    {
        var statusCode = (int)exception.StatusCode;
        logger.LogError(exception, "Maxio API call to {Path} failed with HTTP {StatusCode}.",
            exception.RequestPath, statusCode);

        return statusCode switch
        {
            // Credential/permission problems are server-side misconfigurations; do not
            // surface Maxio's internals to API callers.
            401 or 403 => Results.Problem(
                statusCode: StatusCodes.Status502BadGateway,
                title: "Billing backend authentication failed",
                detail: "The billing system rejected the configured API credentials. Verify the Maxio connection settings."),

            // Business-rule rejections (e.g. a plan requires a payment method) are
            // actionable for the caller.
            422 => Results.Problem(
                statusCode: StatusCodes.Status400BadRequest,
                title: "Billing request rejected",
                detail: JoinErrors(exception)),

            _ => Results.Problem(
                statusCode: StatusCodes.Status502BadGateway,
                title: "Billing backend error",
                detail: $"The billing system returned HTTP {statusCode}. {JoinErrors(exception)}".Trim()),
        };
    }

    private static string JoinErrors(MaxioApiException exception) =>
        exception.Errors.Count > 0 ? string.Join(" ", exception.Errors) : string.Empty;
}