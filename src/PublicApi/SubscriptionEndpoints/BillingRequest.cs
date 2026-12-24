using System;
using System.Threading;
using System.Threading.Tasks;
using MaxioAdvancedBilling.Core.Exceptions;
using MaxioAdvancedBilling.Errors;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Identity;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.eShopWeb.PublicApi.Subscriptions;
using Microsoft.Extensions.Logging;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

internal sealed class BillingRequest(SubscriptionService service, UserManager<ApplicationUser> users,
    ILogger<BillingRequest> logger)
{
    public async Task<IResult> RunAsync(HttpContext context,
        Func<SubscriptionService, ApplicationUser, CancellationToken, Task<IResult>> action)
    {
        context.Response.Headers.CacheControl = "no-store";
        using var scope = logger.BeginScope("Billing {Operation} {TraceId}", context.Request.Path, context.TraceIdentifier);
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(context.RequestAborted);
        budget.CancelAfter(TimeSpan.FromSeconds(30));
        try
        {
            var user = await users.GetUserAsync(context.User);
            if (user == null) return Results.Unauthorized();
            return await action(service, user, budget.Token);
        }
        catch (OperationCanceledException) when (context.RequestAborted.IsCancellationRequested)
        {
            return Results.Empty;
        }
        catch (Exception ex)
        {
            // Never pass provider exception messages, URLs or error payloads to the global middleware.
            var status = ex is ApiException api ? (int?)api.StatusCode : null;
            logger.LogWarning("Billing request failed: {Failure}, provider HTTP {Status}", ex.GetType().Name, status);
            var (code, title) = ex switch
            {
                BillingException problem => (problem.Status, problem.Message),
                OperationCanceledException or SdkTimeoutException => (504, "Billing timed out."),
                ApiException<CreateCustomerError> e when e.Error.TryGetCustomerErrorResponseModel(out _) =>
                    (422, "Billing rejected the customer details."),
                ApiException<CreateSubscriptionError> e when e.Error.TryGetErrorListResponseModel(out _) =>
                    (422, "Billing rejected this enrollment."),
                ApiException when status is 400 or 409 or 422 => (status.Value, "Billing rejected the request."),
                ApiException when status is 429 or 503 => (503, "Billing is temporarily unavailable."),
                SdkException => (502, "Billing could not confirm the request."),
                _ => (500, "Could not process the billing request.")
            };
            return Results.Problem(statusCode: code, title: title);
        }
    }
}
