using System;
using System.Diagnostics;
using System.Security.Claims;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Identity;
using Microsoft.eShopWeb.ApplicationCore.Exceptions;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.Extensions.Logging;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

public sealed class ShopperBilling(IHttpContextAccessor accessor, UserManager<ApplicationUser> users,
    ISubscriptionService service, ILogger<ShopperBilling> logger)
{
    public async Task<IResult> ExecuteAsync(Func<ApplicationUser, ISubscriptionService, CancellationToken, Task<IResult>> action)
    {
        var context = accessor.HttpContext!;
        context.Response.Headers.CacheControl = "no-store";
        var start = Stopwatch.GetTimestamp();
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(context.RequestAborted);
        deadline.CancelAfter(TimeSpan.FromSeconds(20));
        try
        {
            var principal = context.User;
            if (string.IsNullOrEmpty(principal.Identity?.Name)) return Results.Unauthorized();
            var user = await users.FindByNameAsync(principal.Identity.Name).WaitAsync(deadline.Token);
            if (user == null || (principal.FindFirstValue(ClaimTypes.NameIdentifier) is { } id && id != user.Id))
                return Results.Unauthorized();
            var result = await action(user, service, deadline.Token);
            logger.LogInformation("Billing {Operation} returned {Status} in {Duration} ms ({Trace})", context.Request.Path,
                (result as IStatusCodeHttpResult)?.StatusCode, Stopwatch.GetElapsedTime(start).TotalMilliseconds, context.TraceIdentifier);
            return result;
        }
        catch (BillingException ex)
        {
            var (status, code) = ex.Failure switch
            {
                BillingFailure.PlanUnavailable => (422, "plan_unavailable"),
                BillingFailure.CatalogIncomplete => (503, "catalog_incomplete"),
                BillingFailure.Rejected => (422, "billing_request_rejected"),
                BillingFailure.Conflict => (409, "billing_account_conflict"),
                BillingFailure.Timeout => (504, "billing_timeout"),
                BillingFailure.Unavailable => (503, "billing_unavailable"),
                _ => (502, "invalid_billing_response")
            };
            logger.Log(status is 409 or 502 ? LogLevel.Error : LogLevel.Warning,
                "Billing {Operation}: {Code} ({Trace})", context.Request.Path, code, context.TraceIdentifier);
            return Results.Problem(statusCode: status, title: code);
        }
        catch (OperationCanceledException) { return Results.Problem(statusCode: 504, title: "billing_timeout"); }
        catch (Exception ex)
        {
            // The legacy API exception middleware returns exception messages verbatim.
            logger.LogError("Unexpected billing error {Error} ({Trace})", ex.GetType().Name, context.TraceIdentifier);
            return Results.Problem(statusCode: 500, title: "billing_error");
        }
    }
}
