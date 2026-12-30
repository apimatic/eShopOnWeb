using System;
using System.Data.Common;
using System.Net;
using MaxioAdvancedBilling.Core.Exceptions;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Filters;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionBilling;

internal sealed class BillingException(int statusCode, string message) : Exception(message)
{
    public int StatusCode { get; } = statusCode;
}

internal sealed class BillingExceptionFilter(ILogger<BillingExceptionFilter> logger) : IExceptionFilter
{
    public void OnException(ExceptionContext context)
    {
        var exception = context.Exception;
        var problem = exception switch
        {
            BillingException failure => new ProblemDetails { Status = failure.StatusCode, Title = failure.Message },
            SdkTimeoutException => new ProblemDetails { Status = 504, Title = "Billing did not respond in time." },
            SdkConnectionException or ApiException { StatusCode: HttpStatusCode.TooManyRequests or HttpStatusCode.ServiceUnavailable }
                => new ProblemDetails { Status = 503, Title = "Billing is temporarily unavailable." },
            DbException or DbUpdateException => new ProblemDetails { Status = 503, Title = "Billing could not access its records." },
            SdkException => new ProblemDetails { Status = 502, Title = "Billing returned an unexpected response." },
            _ => null
        };

        if (problem is null)
        {
            return;
        }

        var traceId = context.HttpContext.TraceIdentifier;
        if (problem.Status >= 500)
        {
            logger.LogWarning("Billing request {Action} failed with {FailureType} and upstream status {UpstreamStatus}. Trace ID {TraceId}",
                context.ActionDescriptor.DisplayName, exception.GetType().Name, (exception as ApiException)?.StatusCode, traceId);
        }

        problem.Extensions["traceId"] = traceId;
        context.Result = new ObjectResult(problem) { StatusCode = problem.Status };
        context.ExceptionHandled = true;
    }
}
