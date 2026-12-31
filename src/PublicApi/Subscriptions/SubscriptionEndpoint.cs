using System;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Filters;
using Microsoft.Extensions.Logging;

namespace Microsoft.eShopWeb.PublicApi.Subscriptions;

[AttributeUsage(AttributeTargets.Class)]
public sealed class SubscriptionEndpoint : AuthorizeAttribute
{
    public const string PolicyName = "SubscriptionBilling";

    public SubscriptionEndpoint() : base(PolicyName)
    {
    }
}

internal sealed class BillingExceptionFilter(ILogger<BillingExceptionFilter> logger) : IExceptionFilter
{
    public void OnException(ExceptionContext context)
    {
        if (context.Exception is not BillingException exception)
        {
            return;
        }

        if (exception.UpstreamOperation is not null)
        {
            logger.LogWarning("Maxio operation {Operation} failed with status {Status}.",
                exception.UpstreamOperation, exception.UpstreamStatus);
        }

        context.Result = new ObjectResult(new ProblemDetails { Title = exception.Message, Status = exception.StatusCode })
        {
            StatusCode = exception.StatusCode,
            ContentTypes = { "application/problem+json" }
        };
        context.ExceptionHandled = true;
    }
}
