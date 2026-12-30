using System;
using MaxioAdvancedBilling.Core.Exceptions;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Filters;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

internal sealed class BillingException(int status, string message) : Exception(message)
{
    public int Status { get; } = status;

    public static BillingException InvalidUpstreamResponse() =>
        new(StatusCodes.Status502BadGateway, "Maxio returned incomplete or unexpected billing data.");

    public static BillingException NotConfigured() =>
        new(StatusCodes.Status503ServiceUnavailable, "Subscription billing is unavailable.");
}

public sealed class BillingExceptionFilter(ILogger<BillingExceptionFilter> logger) : IExceptionFilter
{
    public void OnException(ExceptionContext context)
    {
        if (context.Exception is OperationCanceledException && context.HttpContext.RequestAborted.IsCancellationRequested)
        {
            context.ExceptionHandled = true;
            return;
        }

        var (status, message) = context.Exception switch
        {
            BillingException exception => (exception.Status, exception.Message),
            OperationCanceledException or SdkTimeoutException =>
                (StatusCodes.Status504GatewayTimeout, "The billing request timed out."),
            SdkException => (StatusCodes.Status502BadGateway, "Maxio could not complete the billing request."),
            DbUpdateException => (StatusCodes.Status503ServiceUnavailable, "The billing request could not be recorded."),
            _ => (StatusCodes.Status500InternalServerError, "The billing request could not be completed.")
        };

        if (status >= 500)
        {
            logger.LogWarning("Billing endpoint {Endpoint} failed with {FailureType}. Provider HTTP status {Status}.",
                context.ActionDescriptor.DisplayName, context.Exception.GetType().Name,
                (int?)(context.Exception as ApiException)?.StatusCode);
        }

        context.Result = new ObjectResult(new ProblemDetails { Title = message, Status = status })
        {
            StatusCode = status,
            ContentTypes = { "application/problem+json" }
        };
        context.ExceptionHandled = true;
    }
}
