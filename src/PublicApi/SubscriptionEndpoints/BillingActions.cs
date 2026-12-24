using System;
using System.Diagnostics;
using System.Security.Claims;
using System.Threading;
using System.Threading.Tasks;
using MaxioAdvancedBilling.Core.Exceptions;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.eShopWeb.PublicApi.Billing;
using Microsoft.Extensions.Logging;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

public sealed class BillingActions(SubscriptionService service, UserManager<ApplicationUser> users, ILogger<BillingActions> logger)
{
    public async Task<ActionResult<T>> RunAsync<T>(ClaimsPrincipal principal,
        Func<SubscriptionService, ApplicationUser, CancellationToken, Task<T>> action, CancellationToken requestAborted)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(requestAborted);
        deadline.CancelAfter(TimeSpan.FromSeconds(30));
        var operation = typeof(T).Name;
        var trace = Activity.Current?.TraceId;
        try
        {
            var user = await users.GetUserAsync(principal);
            if (user == null || string.IsNullOrWhiteSpace(user.Email)) return new UnauthorizedResult();
            var result = await action(service, user, deadline.Token);
            logger.LogInformation("Billing {Operation} confirmed ({TraceId})", operation, trace);
            return result;
        }
        catch (PlanUnavailableException)
        {
            return Problem(400, "Choose a productHandle from the available subscription plans.");
        }
        catch (BillingPendingException)
        {
            requestAborted.ThrowIfCancellationRequested();
            logger.LogWarning("Billing {Operation} awaiting confirmation ({TraceId})", operation, trace);
            return Problem(202, "Billing confirmation pending. Check my-subscriptions before retrying.");
        }
        catch (OperationCanceledException) when (requestAborted.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            // Do not let the general middleware echo SDK exceptions, URLs or upstream bodies.
            var upstream = ex is ApiException api ? (int?)api.StatusCode : null;
            var status = ex switch
            {
                SdkTimeoutException or OperationCanceledException => 504,
                SdkConnectionException => 503,
                ApiException when upstream is 429 or 503 => 503,
                ApiException when upstream is 400 or 409 or 422 => upstream.Value,
                SdkException or InvalidBillingResponseException => 502,
                _ => 500
            };
            logger.Log(status >= 500 ? LogLevel.Error : LogLevel.Warning,
                "Billing {Operation} returned {Status}, upstream {UpstreamStatus} ({TraceId})", operation, status, upstream, trace);
            return Problem(status, status < 500 ? "Billing rejected this request." : "Billing is temporarily unavailable.");
        }
    }

    private static ObjectResult Problem(int status, string title) =>
        new(new ProblemDetails { Status = status, Title = title }) { StatusCode = status };
}
