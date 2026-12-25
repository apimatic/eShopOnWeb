using System;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Filters;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.PublicApi.Subscriptions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

[AttributeUsage(AttributeTargets.Class)]
internal sealed class SubscriptionBillingErrorsAttribute : ExceptionFilterAttribute
{
    public override void OnException(ExceptionContext context)
    {
        var problem = context.Exception switch
        {
            BillingException ex => new ProblemDetails { Status = ex.StatusCode, Title = ex.Message },
            MaxioException { Unavailable: true } => new ProblemDetails { Status = 503, Title = "Subscription billing is temporarily unavailable." },
            MaxioException => new ProblemDetails { Status = 502, Title = "Could not complete the request with the billing provider." },
            DbUpdateException => new ProblemDetails { Status = 503, Title = "Could not save the billing enrollment." },
            _ => null
        };
        if (problem is null)
            return;

        if (context.Exception is MaxioException maxio)
            context.HttpContext.RequestServices.GetRequiredService<ILogger<SubscriptionBillingErrorsAttribute>>()
                .LogWarning("Billing request failed (upstream status {StatusCode}, trace {TraceId}).",
                    maxio.StatusCode, context.HttpContext.TraceIdentifier);

        context.Result = new ObjectResult(problem) { StatusCode = problem.Status, ContentTypes = { "application/problem+json" } };
    }
}
