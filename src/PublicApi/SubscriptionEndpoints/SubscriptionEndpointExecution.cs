using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Http;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

internal static class SubscriptionEndpointExecution
{
    private static readonly TimeSpan TotalRequestBudget = TimeSpan.FromSeconds(30);

    public static async Task<IResult> RunAsync(
        HttpContext context,
        CancellationToken requestCancellation,
        Func<CancellationToken, Task<IResult>> action)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(requestCancellation);
        timeout.CancelAfter(TotalRequestBudget);

        try
        {
            return await action(timeout.Token);
        }
        catch (SubscriptionBillingException exception)
        {
            var extensions = new Dictionary<string, object?>
            {
                ["traceId"] = context.TraceIdentifier,
                ["outcomeUnknown"] = exception.Problem.OutcomeUnknown
            };

            return Results.Problem(
                statusCode: exception.Problem.StatusCode,
                title: exception.Problem.Title,
                extensions: extensions);
        }
        catch (OperationCanceledException) when (!requestCancellation.IsCancellationRequested)
        {
            return Results.Problem(
                statusCode: StatusCodes.Status503ServiceUnavailable,
                title: "The billing request timed out.",
                extensions: new Dictionary<string, object?>
                {
                    ["traceId"] = context.TraceIdentifier,
                    ["outcomeUnknown"] = true
                });
        }
    }
}
