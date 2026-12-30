using System;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Filters;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

internal sealed class BillingException(int statusCode, string message) : Exception(message)
{
    public int StatusCode { get; } = statusCode;
}

internal sealed class BillingErrorsAttribute : ExceptionFilterAttribute
{
    public override void OnException(ExceptionContext context)
    {
        if (context.Exception is BillingException exception)
        {
            context.Result = new ObjectResult(new ProblemDetails { Title = exception.Message, Status = exception.StatusCode })
            {
                StatusCode = exception.StatusCode
            };
        }
    }
}
