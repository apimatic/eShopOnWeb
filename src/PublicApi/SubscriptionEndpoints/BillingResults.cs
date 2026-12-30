using System;
using System.Net;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Http;
using Microsoft.eShopWeb.PublicApi.Billing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

/// <summary>
/// The one place billing failures become HTTP results, applied identically by every subscription endpoint:
/// caller mistakes keep a 4xx, our own configuration/quota problems and provider failures become 5xx, and an
/// unknown outcome says that retrying is safe (every write re-checks the provider before acting).
/// </summary>
public static class BillingResults
{
    public static async Task<IResult> Guard(HttpContext httpContext, Func<Task<IResult>> action)
    {
        var requestAborted = httpContext.RequestAborted;
        try
        {
            return await action();
        }
        catch (SubscriptionRequestException ex)
        {
            return Error(httpContext, (int)ex.StatusCode, ex.Message);
        }
        catch (BillingProviderException ex)
        {
            return ex.Kind switch
            {
                BillingFailureKind.Rejected => Error(httpContext,
                    ex.StatusCode is { } status && (int)status is >= 400 and < 500 ? (int)status : StatusCodes.Status422UnprocessableEntity,
                    ex.Message, ex),
                BillingFailureKind.NotFound => Error(httpContext, StatusCodes.Status404NotFound, "The requested billing record was not found."),
                BillingFailureKind.Throttled => WithRetryAfter(httpContext,
                    Error(httpContext, StatusCodes.Status503ServiceUnavailable, "Billing is busy right now; please retry shortly.")),
                BillingFailureKind.OutcomeUnknown => WithRetryAfter(httpContext,
                    Error(httpContext, StatusCodes.Status503ServiceUnavailable,
                        "The billing provider did not confirm the outcome. Retrying the same request is safe.")),
                BillingFailureKind.Misconfigured => Error(httpContext, StatusCodes.Status502BadGateway, "Billing is temporarily unavailable."),
                _ => Error(httpContext, StatusCodes.Status502BadGateway, "Billing is temporarily unavailable."),
            };
        }
        catch (OperationCanceledException) when (!requestAborted.IsCancellationRequested)
        {
            // Our own budget ran out (the caller is still connected).
            Logger(httpContext).LogWarning("Billing request {TraceId} exceeded its time budget.", httpContext.TraceIdentifier);
            return Error(httpContext, StatusCodes.Status504GatewayTimeout,
                "Billing did not answer in time. Retrying the same request is safe.");
        }
    }

    private static IResult Error(HttpContext httpContext, int status, string message, BillingProviderException? ex = null) =>
        Results.Json(new BillingErrorResponse
        {
            StatusCode = status,
            Message = message,
            Errors = ex is { ProviderErrors.Count: > 0 } ? ex.ProviderErrors : null,
            TraceId = httpContext.TraceIdentifier,
        }, statusCode: status);

    private static IResult WithRetryAfter(HttpContext httpContext, IResult result)
    {
        httpContext.Response.Headers.RetryAfter = "30";
        return result;
    }

    private static ILogger Logger(HttpContext httpContext) =>
        httpContext.RequestServices.GetRequiredService<ILoggerFactory>().CreateLogger(typeof(BillingResults).FullName!);
}
