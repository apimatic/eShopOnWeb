using System;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Filters;
using Microsoft.Extensions.Logging;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

internal sealed class BillingErrorFilter(ILogger<BillingErrorFilter> logger) : IExceptionFilter
{
    public void OnException(ExceptionContext context)
    {
        var error = context.Exception switch
        {
            BillingException billing => billing,
            Maxio.MaxioHttpException upstream => upstream.AsBillingException(),
            _ => null
        };
        if (error is null) return;

        if (error.StatusCode >= StatusCodes.Status500InternalServerError)
        {
            // Do not log upstream bodies, which can contain billing and customer information.
            logger.LogWarning("Subscription billing failed: {Reason} (Maxio HTTP status: {UpstreamStatus}).",
                error.Message, error.UpstreamStatus);
        }
        context.Result = new ObjectResult(new ProblemDetails { Status = error.StatusCode, Title = error.Message })
        {
            StatusCode = error.StatusCode,
            ContentTypes = { "application/problem+json" }
        };
        context.ExceptionHandled = true;
    }
}

internal sealed class BillingException(int statusCode, string message, int? upstreamStatus = null) : Exception(message)
{
    public int StatusCode { get; } = statusCode;
    public int? UpstreamStatus { get; } = upstreamStatus;

    public static BillingException InvalidResponse() =>
        new(StatusCodes.Status502BadGateway, "Maxio returned an invalid billing response.");
}
