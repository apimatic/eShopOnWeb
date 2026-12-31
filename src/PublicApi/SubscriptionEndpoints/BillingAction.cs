using System;
using System.Net;
using System.Threading;
using System.Threading.Tasks;
using MaxioAdvancedBilling.Core.Exceptions;
using MaxioAdvancedBilling.Errors;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

public sealed class BillingAction(ILogger<BillingAction> logger)
{
    public async Task<ActionResult<T>> RunAsync<T>(Func<CancellationToken, Task<T>> action, CancellationToken ct)
    {
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(ct);
        budget.CancelAfter(TimeSpan.FromSeconds(30));
        try
        {
            return new OkObjectResult(await action(budget.Token));
        }
        catch (UnauthorizedAccessException)
        {
            return new UnauthorizedResult();
        }
        catch (PlanUnavailableException)
        {
            return Problem(400, "Choose an available product handle from subscription-plans.");
        }
        catch (BillingPendingException)
        {
            return Problem(409, "Enrollment is awaiting confirmation. Check my-subscriptions before retrying.");
        }
        catch (Exception ex)
        {
            // Never forward provider bodies or exception messages to logs or the caller.
            logger.LogWarning("Billing request failed ({Kind}, {Status})", ex.GetType().Name, (ex as ApiException)?.StatusCode);
            return ex switch
            {
                ApiException<CreateCustomerError> e when e.Error.TryGetCustomerErrorResponseModel(out _) =>
                    Problem(422, "Billing could not accept the shopper profile."),
                ApiException<CreateSubscriptionError> e when e.Error.TryGetErrorListResponseModel(out _) =>
                    Problem(422, "Billing could not accept this enrollment."),
                SdkTimeoutException or OperationCanceledException => Problem(504, "Billing timed out."),
                SdkConnectionException or ApiException { StatusCode: HttpStatusCode.TooManyRequests or >= HttpStatusCode.InternalServerError } =>
                    Problem(503, "Billing is temporarily unavailable."),
                SdkException or InvalidBillingResponseException =>
                    Problem(502, "The billing provider returned an unexpected response."),
                _ => Problem(500, "The billing request could not be completed.")
            };
        }
    }

    private static ObjectResult Problem(int status, string title) =>
        new ObjectResult(new ProblemDetails { Status = status, Title = title }) { StatusCode = status };
}
