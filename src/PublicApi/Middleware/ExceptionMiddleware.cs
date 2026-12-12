using System;
using System.Net;
using System.Threading.Tasks;
using BlazorShared.Models;
using Microsoft.AspNetCore.Http;
using Microsoft.eShopWeb.ApplicationCore.Exceptions;

namespace Microsoft.eShopWeb.PublicApi.Middleware;

public class ExceptionMiddleware
{
    private readonly RequestDelegate _next;

    public ExceptionMiddleware(RequestDelegate next)
    {
        _next = next;
    }

    public async Task InvokeAsync(HttpContext httpContext)
    {
        try
        {
            await _next(httpContext);
        }
        catch (Exception ex)
        {
            await HandleExceptionAsync(httpContext, ex);        
        }
    }

    private async Task HandleExceptionAsync(HttpContext context, Exception exception)
    {
        context.Response.ContentType = "application/json";

        if (exception is BillingException billingException)
        {
            context.Response.StatusCode = BillingStatusCode(billingException);
            if (context.Response.StatusCode == (int)HttpStatusCode.ServiceUnavailable)
            {
                context.Response.Headers.RetryAfter = "5";
            }

            // Billing exceptions carry caller-safe messages only; the provider's details stay in the logs.
            await context.Response.WriteAsync(new ErrorDetails()
            {
                StatusCode = context.Response.StatusCode,
                Message = billingException.Message
            }.ToString());
        }
        else if (exception is DuplicateException duplicationException)
        {
            context.Response.StatusCode = (int)HttpStatusCode.Conflict;
            await context.Response.WriteAsync(new ErrorDetails()
            {
                StatusCode = context.Response.StatusCode,
                Message = duplicationException.Message
            }.ToString());
        }
        else
        {
            context.Response.StatusCode = (int)HttpStatusCode.InternalServerError;
            await context.Response.WriteAsync(new ErrorDetails()
            {
                StatusCode = context.Response.StatusCode,
                Message = exception.Message
            }.ToString());
        }
    }

    private static int BillingStatusCode(BillingException exception) => exception switch
    {
        // The shopper asked for something the catalog does not offer.
        SubscriptionPlanNotFoundException => StatusCodes.Status400BadRequest,
        // Another request for the same shopper/plan is still running.
        SubscriptionInProgressException => StatusCodes.Status409Conflict,
        // The billing system refused the request for a reason the shopper can act on: keep its 4xx.
        BillingRequestRejectedException rejected when rejected.StatusCode is >= 400 and < 500
            and not (401 or 403 or 429) => rejected.StatusCode,
        BillingRequestRejectedException => StatusCodes.Status422UnprocessableEntity,
        // No answer, throttled or temporarily refusing: try again later.
        BillingUnavailableException { ProviderStatusCode: null or 429 or 503 } => StatusCodes.Status503ServiceUnavailable,
        // Our credentials or configuration, a provider 5xx, or an unreadable response: not the shopper's fault.
        _ => StatusCodes.Status502BadGateway,
    };
}
