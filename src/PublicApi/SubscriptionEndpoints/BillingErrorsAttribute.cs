using System;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Filters;
using Microsoft.eShopWeb.ApplicationCore.Exceptions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

internal sealed class BillingErrorsAttribute : ExceptionFilterAttribute
{
    public override void OnException(ExceptionContext context)
    {
        if (context.Exception is OperationCanceledException && context.HttpContext.RequestAborted.IsCancellationRequested)
        {
            context.Result = new StatusCodeResult(499);
            return;
        }

        var (status, title) = (context.Exception as BillingException)?.Failure switch
        {
            BillingFailure.PlanUnavailable => (404, "This plan is unavailable."),
            BillingFailure.Rejected => (422, "Billing rejected this enrollment."),
            BillingFailure.Unavailable => (503, "Billing is temporarily unavailable."),
            BillingFailure.Timeout => (504, "Billing timed out. Check your subscriptions before retrying."),
            BillingFailure.InvalidResponse => (502, "Unexpected response from billing."),
            _ => (500, "Unable to complete the subscription request.")
        };

        if (status >= 500)
        {
            var logger = context.HttpContext.RequestServices.GetRequiredService<ILogger<BillingErrorsAttribute>>();
            logger.LogError("Billing request failed with {Status} ({ExceptionType}), trace {TraceId}",
                status, context.Exception.GetType().Name, context.HttpContext.TraceIdentifier);
        }

        context.Result = new ObjectResult(new ProblemDetails { Status = status, Title = title }) { StatusCode = status };
    }
}
