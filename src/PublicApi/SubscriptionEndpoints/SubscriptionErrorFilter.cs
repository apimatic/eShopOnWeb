using System;
using System.Net;
using MaxioAdvancedBilling.Core.Exceptions;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Filters;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

public sealed class SubscriptionErrorFilter(ILogger<SubscriptionErrorFilter> logger) : IExceptionFilter
{
    public void OnException(ExceptionContext context)
    {
        var upstreamStatus = (context.Exception as ApiException)?.StatusCode;
        var (status, title) = context.Exception switch
        {
            BillingException error => (error.StatusCode, error.Message),
            OperationCanceledException when !context.HttpContext.RequestAborted.IsCancellationRequested =>
                (StatusCodes.Status504GatewayTimeout, "Billing did not respond in time."),
            SdkTimeoutException => (StatusCodes.Status504GatewayTimeout, "Billing did not respond in time."),
            ApiException when upstreamStatus == HttpStatusCode.UnprocessableEntity =>
                (StatusCodes.Status422UnprocessableEntity, "Billing could not accept this signup."),
            SdkConnectionException or DbUpdateException =>
                (StatusCodes.Status503ServiceUnavailable, "Subscription billing is temporarily unavailable."),
            ApiException when upstreamStatus is HttpStatusCode.TooManyRequests or HttpStatusCode.ServiceUnavailable =>
                (StatusCodes.Status503ServiceUnavailable, "Subscription billing is temporarily unavailable."),
            SdkException => (StatusCodes.Status502BadGateway, "Billing returned an unexpected response."),
            _ => (0, string.Empty)
        };

        if (status == 0)
        {
            return;
        }

        if (status >= 500 || context.Exception is SdkException)
        {
            logger.LogWarning("Subscription request {TraceId} returned {Status} after {ErrorType} (upstream HTTP {UpstreamStatus})",
                context.HttpContext.TraceIdentifier, status, context.Exception.GetType().Name, upstreamStatus);
        }

        context.Result = new ObjectResult(new ProblemDetails { Status = status, Title = title })
        {
            StatusCode = status
        };
        context.ExceptionHandled = true;
    }
}
