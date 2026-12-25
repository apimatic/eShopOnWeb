using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Identity;
using Microsoft.eShopWeb.ApplicationCore.Exceptions;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.Extensions.Logging;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

public sealed class BillingRequest(UserManager<ApplicationUser> users, ISubscriptionService billing, ILogger<BillingRequest> logger)
{
    public async Task<IResult> RunAsync(HttpContext context, Func<ISubscriptionService, ApplicationUser, CancellationToken, Task<IResult>> action)
    {
        var start = Stopwatch.GetTimestamp();
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(context.RequestAborted);
        budget.CancelAfter(TimeSpan.FromSeconds(30));
        context.Response.Headers.CacheControl = "no-store";
        try
        {
            var user = await users.GetUserAsync(context.User);
            if (user == null) return Results.Unauthorized();
            var result = await action(billing, user, budget.Token);
            logger.LogInformation("{Operation} HTTP {Status} in {Elapsed} ms, trace {TraceId}",
                context.Request.Path, (result as IStatusCodeHttpResult)?.StatusCode, Stopwatch.GetElapsedTime(start).TotalMilliseconds, context.TraceIdentifier);
            return result;
        }
        catch (BillingException ex)
        {
            logger.LogWarning("{Operation}: {Failure}, trace {TraceId}", context.Request.Path, ex.Failure, context.TraceIdentifier);
            return ex.Failure switch
            {
                BillingFailure.InvalidPlan => Results.Problem("Choose an available productHandle.", statusCode: 400),
                BillingFailure.IncompleteCatalog => Results.Problem("The plan list is incomplete.", statusCode: 503,
                    extensions: new Dictionary<string, object?> { ["code"] = "plan_catalog_incomplete" }),
                BillingFailure.Pending => Results.Accepted("/api/my-subscriptions", new { status = "pending" }),
                BillingFailure.Rejected => Results.Problem("The billing details were rejected.", statusCode: 422),
                BillingFailure.Unavailable => Results.Problem("Billing temporarily unavailable.", statusCode: 503),
                BillingFailure.Timeout => TimeoutProblem(),
                _ => Results.Problem("Invalid response from the billing provider.", statusCode: 502)
            };
        }
        catch (OperationCanceledException) when (budget.IsCancellationRequested)
        {
            return TimeoutProblem();
        }
        catch (Exception ex)
        {
            // The host's generic exception middleware returns exception.Message; never expose it for billing.
            logger.LogError("Billing failed: {Failure}, trace {TraceId}", ex.GetType().Name, context.TraceIdentifier);
            return Results.Problem("Unable to process billing request.", statusCode: 500);
        }
    }

    private static IResult TimeoutProblem() => Results.Problem("Billing request timed out.", statusCode: 504);
}
