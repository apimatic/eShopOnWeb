using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Filters;
using Microsoft.eShopWeb.Infrastructure.Billing;
using Microsoft.Extensions.Logging;

namespace Microsoft.eShopWeb.PublicApi.Subscriptions;

internal sealed class BillingExceptionFilter(ILogger<BillingExceptionFilter> logger) : IExceptionFilter
{
    public void OnException(ExceptionContext context)
    {
        if (context.Exception is not BillingException exception) return;

        var (status, title) = exception.Failure switch
        {
            BillingFailure.PlanUnavailable => (StatusCodes.Status404NotFound, "Subscription plan is not available."),
            BillingFailure.EmailRequired => (StatusCodes.Status409Conflict, "An account email is required to subscribe."),
            BillingFailure.EnrollmentRejected => (StatusCodes.Status422UnprocessableEntity, "Billing declined this enrollment."),
            BillingFailure.NotConfigured or BillingFailure.Unavailable =>
                (StatusCodes.Status503ServiceUnavailable, "Subscription billing is unavailable."),
            BillingFailure.Timeout => (StatusCodes.Status504GatewayTimeout, "Subscription billing did not respond in time."),
            _ => (StatusCodes.Status502BadGateway, "Subscription billing could not complete the request.")
        };
        if (status >= 500 || exception.UpstreamStatus is not null)
        {
            logger.LogWarning("Subscription billing failure {Failure} (upstream status {Status}).",
                exception.Failure, (int?)exception.UpstreamStatus);
        }
        context.Result = new ObjectResult(new ProblemDetails { Status = status, Title = title })
        {
            StatusCode = status,
            ContentTypes = { "application/problem+json" }
        };
    }
}
