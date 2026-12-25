using System;
using System.Diagnostics;
using System.Net;
using MaxioAdvancedBilling.Core.Exceptions;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;

namespace Microsoft.eShopWeb.PublicApi.Maxio;

internal static class MaxioEndpointResults
{
    public static bool CanHandle(Exception exception) => exception is MaxioIntegrationException or SdkException;

    public static IResult FromException(Exception exception, ILogger logger, string operation)
    {
        var traceId = Activity.Current?.TraceId.ToString() ?? "unavailable";
        if (exception is MaxioIntegrationException integrationException)
        {
            logger.LogWarning(
                "Subscription operation {Operation} returned {StatusCode}; trace {TraceId}.",
                operation,
                integrationException.StatusCode,
                traceId);
            return Results.Problem(
                statusCode: integrationException.StatusCode,
                title: integrationException.Title,
                detail: integrationException.Message);
        }

        HttpStatusCode? status = exception is ApiException apiException ? apiException.StatusCode : null;
        logger.LogError(exception, "Maxio SDK operation {Operation} failed with status {StatusCode}; trace {TraceId}.", operation, status, traceId);
        return Results.Problem(
            statusCode: StatusCodes.Status502BadGateway,
            title: "Billing service unavailable",
            detail: "The billing service could not complete this request.");
    }
}
