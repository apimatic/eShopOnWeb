using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using MaxioAdvancedBilling.Core.Exceptions;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;

namespace Microsoft.eShopWeb.PublicApi.Subscriptions;

internal static class SubscriptionEndpointExecution
{
    private static readonly TimeSpan RequestBudget = TimeSpan.FromSeconds(30);

    public static async Task<IResult> RunAsync(
        HttpContext httpContext,
        CancellationToken requestCancellation,
        Func<CancellationToken, Task<IResult>> operation,
        ILogger logger)
    {
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(requestCancellation);
        budget.CancelAfter(RequestBudget);

        try
        {
            return await operation(budget.Token);
        }
        catch (MaxioBillingException exception)
        {
            logger.LogWarning(exception, "Subscription request failed with HTTP {StatusCode}. TraceId={TraceId}", exception.StatusCode, httpContext.TraceIdentifier);
            return Results.Problem(
                statusCode: exception.StatusCode,
                title: exception.Message,
                extensions: new Dictionary<string, object?> { ["traceId"] = httpContext.TraceIdentifier });
        }
        catch (ResponseDeserializationException exception)
        {
            logger.LogError(exception, "Maxio returned a response that did not match its generated model. TraceId={TraceId}", httpContext.TraceIdentifier);
            return Results.Problem(
                statusCode: StatusCodes.Status502BadGateway,
                title: "The billing provider returned an unreadable response.",
                extensions: new Dictionary<string, object?> { ["traceId"] = httpContext.TraceIdentifier });
        }
        catch (SdkTimeoutException exception)
        {
            logger.LogWarning(exception, "Maxio request timed out. TraceId={TraceId}", httpContext.TraceIdentifier);
            return Results.Problem(
                statusCode: StatusCodes.Status504GatewayTimeout,
                title: "The billing provider did not respond in time.",
                extensions: new Dictionary<string, object?> { ["traceId"] = httpContext.TraceIdentifier });
        }
        catch (SdkConnectionException exception)
        {
            logger.LogWarning(exception, "Maxio could not be reached. TraceId={TraceId}", httpContext.TraceIdentifier);
            return Results.Problem(
                statusCode: StatusCodes.Status502BadGateway,
                title: "The billing provider is temporarily unavailable.",
                extensions: new Dictionary<string, object?> { ["traceId"] = httpContext.TraceIdentifier });
        }
        catch (SdkException exception)
        {
            logger.LogError(exception, "Maxio SDK request failed. TraceId={TraceId}", httpContext.TraceIdentifier);
            return Results.Problem(
                statusCode: StatusCodes.Status502BadGateway,
                title: "The billing provider is temporarily unavailable.",
                extensions: new Dictionary<string, object?> { ["traceId"] = httpContext.TraceIdentifier });
        }
        catch (OperationCanceledException) when (!requestCancellation.IsCancellationRequested)
        {
            logger.LogWarning("Subscription request exceeded its {BudgetSeconds}-second time budget. TraceId={TraceId}", RequestBudget.TotalSeconds, httpContext.TraceIdentifier);
            return Results.Problem(
                statusCode: StatusCodes.Status504GatewayTimeout,
                title: "The subscription request timed out.",
                extensions: new Dictionary<string, object?> { ["traceId"] = httpContext.TraceIdentifier });
        }
    }
}
