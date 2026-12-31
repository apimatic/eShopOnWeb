using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Filters;
using Microsoft.Extensions.Logging;

namespace Microsoft.eShopWeb.PublicApi.Billing;

internal sealed class BillingExceptionFilter(ILogger<BillingExceptionFilter> logger) : IExceptionFilter
{
    public void OnException(ExceptionContext context)
    {
        if (context.Exception is not BillingException error)
        {
            return;
        }

        if (error.StatusCode >= 500)
        {
            logger.LogWarning("Subscription billing failed with HTTP {StatusCode}. Maxio HTTP status was {MaxioStatus}.",
                error.StatusCode, error.MaxioStatus);
        }

        context.Result = new ObjectResult(new ProblemDetails { Status = error.StatusCode, Title = error.Message })
        {
            StatusCode = error.StatusCode,
            ContentTypes = { "application/problem+json" }
        };
        context.ExceptionHandled = true;
    }
}
