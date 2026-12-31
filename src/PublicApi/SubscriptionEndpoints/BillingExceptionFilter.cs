using System;
using System.Threading.Tasks;
using MaxioAdvancedBilling.Core.Exceptions;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Filters;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

internal sealed class BillingException(int statusCode, string message, Exception? innerException = null)
    : Exception(message, innerException)
{
    public int StatusCode { get; } = statusCode;
}

internal sealed class BillingExceptionFilter(ILogger<BillingExceptionFilter> logger) : IAsyncExceptionFilter
{
    public Task OnExceptionAsync(ExceptionContext context)
    {
        if (context.Exception is OperationCanceledException && context.HttpContext.RequestAborted.IsCancellationRequested)
        {
            context.Result = new EmptyResult();
            context.ExceptionHandled = true;
            return Task.CompletedTask;
        }

        var problem = context.Exception switch
        {
            BillingException billing => new ProblemDetails { Status = billing.StatusCode, Title = billing.Message },
            SdkTimeoutException or OperationCanceledException => new ProblemDetails
            {
                Status = StatusCodes.Status504GatewayTimeout,
                Title = "Subscription billing timed out."
            },
            SdkException => new ProblemDetails
            {
                Status = StatusCodes.Status502BadGateway,
                Title = "The billing provider could not complete the request."
            },
            DbUpdateException or SqlException => new ProblemDetails
            {
                Status = StatusCodes.Status503ServiceUnavailable,
                Title = "Subscription billing is temporarily unavailable."
            },
            _ => new ProblemDetails
            {
                Status = StatusCodes.Status500InternalServerError,
                Title = "Subscription billing could not complete the request."
            }
        };

        var cause = context.Exception is BillingException { InnerException: { } inner } ? inner : context.Exception;
        if (cause is SdkException || problem.Status >= 500)
        {
            logger.LogWarning("Billing request {TraceId} returned {StatusCode}. Failure {FailureType}, provider status {ProviderStatus}.",
                context.HttpContext.TraceIdentifier, problem.Status, cause.GetType().Name, (int?)(cause as ApiException)?.StatusCode);
        }

        if (problem.Status == StatusCodes.Status409Conflict)
        {
            context.HttpContext.Response.Headers.RetryAfter = "2";
        }

        context.Result = new ObjectResult(problem) { StatusCode = problem.Status };
        context.ExceptionHandled = true;
        return Task.CompletedTask;
    }
}
