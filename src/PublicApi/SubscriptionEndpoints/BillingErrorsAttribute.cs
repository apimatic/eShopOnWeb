using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Filters;
using Microsoft.eShopWeb.ApplicationCore.Exceptions;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

internal sealed class BillingErrorsAttribute : ExceptionFilterAttribute
{
    public override void OnException(ExceptionContext context)
    {
        if (context.Exception is not BillingException error) return;

        var (status, title) = error.Failure switch
        {
            BillingFailure.UnknownPlan => (404, "This plan is unavailable."),
            BillingFailure.Rejected => (422, "Billing declined the enrollment. Check your billing details."),
            BillingFailure.Unavailable => (503, "Billing is temporarily unavailable."),
            BillingFailure.Timeout => (504, "Billing timed out. Check your subscriptions before retrying."),
            _ => (502, "Unexpected response from the billing provider.")
        };

        context.Result = new ObjectResult(new ProblemDetails { Status = status, Title = title }) { StatusCode = status };
        context.ExceptionHandled = true;
    }
}
