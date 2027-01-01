using System;
using System.Globalization;
using System.Net;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Filters;
using Microsoft.eShopWeb.Infrastructure.Billing;
using Microsoft.Extensions.Logging;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

internal sealed class BillingExceptionFilter(ILogger<BillingExceptionFilter> logger) : IExceptionFilter
{
    public void OnException(ExceptionContext context)
    {
        if (context.Exception is not MaxioBillingException error)
        {
            return;
        }

        var (status, title) = error.UpstreamStatus switch
        {
            HttpStatusCode.Conflict => (StatusCodes.Status409Conflict, "Signup may still be processing. Retry the same plan."),
            HttpStatusCode.UnprocessableEntity => (StatusCodes.Status422UnprocessableEntity, "Billing could not accept this request."),
            HttpStatusCode.TooManyRequests or HttpStatusCode.ServiceUnavailable =>
                (StatusCodes.Status503ServiceUnavailable, "Billing is temporarily unavailable."),
            _ => (StatusCodes.Status502BadGateway, "Billing could not complete this request.")
        };

        if (error.RetryAfter.HasValue || error.UpstreamStatus == HttpStatusCode.TooManyRequests)
        {
            var seconds = Math.Max(0, Math.Ceiling((error.RetryAfter ?? TimeSpan.FromMinutes(2)).TotalSeconds));
            context.HttpContext.Response.Headers.RetryAfter = seconds.ToString(CultureInfo.InvariantCulture);
        }

        logger.LogWarning("Billing request failed with upstream status {Status}.", error.UpstreamStatus);
        context.Result = new ObjectResult(new ProblemDetails { Status = status, Title = title }) { StatusCode = status };
        context.ExceptionHandled = true;
    }
}
