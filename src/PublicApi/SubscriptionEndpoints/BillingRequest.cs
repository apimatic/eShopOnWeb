using System;
using System.Net;
using System.Security.Claims;
using System.Threading;
using System.Threading.Tasks;
using MaxioAdvancedBilling.Core.Exceptions;
using MaxioAdvancedBilling.Errors;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.Extensions.Logging;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

public sealed class BillingRequest(AppIdentityDbContext db, SubscriptionService service, ILogger<BillingRequest> logger)
{
    internal async Task<ActionResult<T>> ExecuteAsync<T>(ControllerBase endpoint,
        Func<SubscriptionService, ApplicationUser, CancellationToken, Task<T>> action, CancellationToken requestAborted)
    {
        var context = endpoint.HttpContext;
        context.Response.Headers.CacheControl = "no-store";
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(requestAborted);
        deadline.CancelAfter(TimeSpan.FromSeconds(30));
        try
        {
            var id = endpoint.User.FindFirstValue(ClaimTypes.NameIdentifier);
            if (string.IsNullOrWhiteSpace(id))
                return endpoint.Unauthorized();

            var user = await db.Users.AsNoTracking().SingleOrDefaultAsync(u => u.Id == id, deadline.Token);
            if (user == null || string.IsNullOrWhiteSpace(user.Email))
                return endpoint.Unauthorized();

            return endpoint.Ok(await action(service, user, deadline.Token));
        }
        catch (UnavailablePlanException)
        {
            return endpoint.Problem(statusCode: 400, title: "Choose a productHandle from the available subscription plans.");
        }
        catch (BillingPendingException)
        {
            logger.LogWarning("Billing confirmation pending for request {TraceId}", context.TraceIdentifier);
            return endpoint.Problem(statusCode: 409, title: "Enrollment is awaiting confirmation. Check My Subscriptions.");
        }
        catch (Exception ex)
        {
            // The application's general exception middleware exposes exception messages.
            // Never pass SDK or database exceptions through it on billing routes.
            var (status, title) = ex switch
            {
                ApiException<CreateCustomerError> e when e.Error.TryGetCustomerErrorResponseModel(out _) =>
                    (422, "The billing profile could not be accepted."),
                ApiException<CreateSubscriptionError> e when e.Error.TryGetErrorListResponseModel(out _) =>
                    (422, "The subscription could not be accepted."),
                ApiException { StatusCode: HttpStatusCode.TooManyRequests } or SdkConnectionException =>
                    (503, "Billing is temporarily unavailable."),
                OperationCanceledException => (504, "Billing confirmation timed out."),
                SdkException or BillingDataException => (502, "Billing could not be confirmed."),
                _ => (500, "The billing request could not be completed.")
            };
            logger.Log(status == 500 ? LogLevel.Error : LogLevel.Warning,
                "Billing {Action} failed with {Failure} (upstream HTTP {Status}) for request {TraceId}",
                endpoint.GetType().Name, ex.GetType().Name, (ex as ApiException)?.StatusCode, context.TraceIdentifier);
            return endpoint.Problem(statusCode: status, title: title);
        }
    }
}
