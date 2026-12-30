using System;
using System.Net;
using System.Threading;
using System.Threading.Tasks;
using MaxioAdvancedBilling.Core.Exceptions;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.eShopWeb.PublicApi.Billing;
using Microsoft.Extensions.Logging;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

public sealed class SubscriptionActions(SubscriptionService service, UserManager<ApplicationUser> users,
    ILogger<SubscriptionActions> logger)
{
    internal async Task<ActionResult<T>> ExecuteAsync<T>(ControllerBase endpoint,
        Func<SubscriptionService, ApplicationUser, CancellationToken, Task<ActionResult<T>>> action,
        CancellationToken cancellationToken)
    {
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        budget.CancelAfter(TimeSpan.FromSeconds(30));
        endpoint.Response.Headers.CacheControl = "no-store";
        try
        {
            var user = await users.GetUserAsync(endpoint.User);
            if (user == null)
                return endpoint.Unauthorized();
            return await action(service, user, budget.Token);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            var upstream = (ex as ApiException)?.StatusCode;
            logger.LogWarning("Billing {Action} returned {Failure}, upstream {Status}, trace {Trace}",
                endpoint.GetType().Name, ex.GetType().Name, upstream, endpoint.HttpContext.TraceIdentifier);

            var (status, title) = ex switch
            {
                BillingPendingException => (409, "Enrollment is being confirmed. Check your subscriptions."),
                OperationCanceledException or SdkTimeoutException => (504, "Billing timed out."),
                SdkConnectionException or ApiException { StatusCode: HttpStatusCode.TooManyRequests } =>
                    (503, "Billing is temporarily unavailable."),
                ApiException { StatusCode: HttpStatusCode.UnprocessableEntity } =>
                    (422, "Billing could not accept this enrollment."),
                ApiException { StatusCode: HttpStatusCode.Conflict } => (409, "Enrollment conflict."),
                SdkException or InvalidBillingResponseException => (502, "Billing returned an unexpected response."),
                _ => (500, "Unable to process the billing request.")
            };
            return endpoint.Problem(statusCode: status, title: title);
        }
    }
}
