using System;
using System.Data.Common;
using System.Net;
using MaxioAdvancedBilling.Core.Exceptions;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Filters;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

public sealed class BillingExceptionFilter(ILogger<BillingExceptionFilter> logger) : IExceptionFilter
{
    public void OnException(ExceptionContext context)
    {
        var exception = context.Exception;
        var (status, title) = exception switch
        {
            BillingException billing => (billing.StatusCode, billing.Message),
            OperationCanceledException when !context.HttpContext.RequestAborted.IsCancellationRequested
                => (StatusCodes.Status504GatewayTimeout, "The billing request timed out."),
            SdkTimeoutException => (StatusCodes.Status504GatewayTimeout, "The billing provider timed out."),
            SdkConnectionException => (StatusCodes.Status503ServiceUnavailable, "The billing provider is temporarily unreachable."),
            ResponseDeserializationException => (StatusCodes.Status502BadGateway, "The billing provider returned an unreadable response."),
            ApiException { StatusCode: HttpStatusCode.UnprocessableEntity }
                => (StatusCodes.Status422UnprocessableEntity, "The billing provider could not accept the enrollment."),
            ApiException { StatusCode: HttpStatusCode.TooManyRequests or HttpStatusCode.ServiceUnavailable }
                => (StatusCodes.Status503ServiceUnavailable, "The billing provider is temporarily unavailable."),
            SdkException => (StatusCodes.Status502BadGateway, "The billing provider rejected the request or returned an error."),
            DbUpdateException or DbException => (StatusCodes.Status503ServiceUnavailable, "Enrollment storage is temporarily unavailable."),
            _ => (0, "")
        };
        if (status == 0)
        {
            return;
        }

        if (status >= 500 || exception is SdkException)
        {
            logger.LogWarning("Billing request {TraceId} failed with {ErrorType}, provider status {ProviderStatus}, HTTP {Status}.",
                context.HttpContext.TraceIdentifier, exception.GetType().Name, (exception as ApiException)?.StatusCode, status);
        }

        context.Result = new ObjectResult(new ProblemDetails { Status = status, Title = title }) { StatusCode = status };
        context.ExceptionHandled = true;
    }
}
