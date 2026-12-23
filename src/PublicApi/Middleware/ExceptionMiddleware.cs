using System;
using System.Globalization;
using System.Net;
using System.Threading.Tasks;
using BlazorShared.Models;
using Microsoft.AspNetCore.Http;
using Microsoft.eShopWeb.ApplicationCore.Exceptions;
using Microsoft.Extensions.Logging;

namespace Microsoft.eShopWeb.PublicApi.Middleware;

public class ExceptionMiddleware
{
    private readonly RequestDelegate _next;
    private readonly ILogger<ExceptionMiddleware> _logger;

    public ExceptionMiddleware(RequestDelegate next, ILogger<ExceptionMiddleware> logger)
    {
        _next = next;
        _logger = logger;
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

        if (exception is DuplicateException duplicationException)
        {
            context.Response.StatusCode = (int)HttpStatusCode.Conflict;
            await context.Response.WriteAsync(new ErrorDetails()
            {
                StatusCode = context.Response.StatusCode,
                Message = duplicationException.Message
            }.ToString());
        }
        else if (exception is BadHttpRequestException badRequest)
        {
            // Unreadable input; thrown rather than answered directly by minimal APIs in Development.
            context.Response.StatusCode = badRequest.StatusCode;
            await context.Response.WriteAsync(new ErrorDetails()
            {
                StatusCode = context.Response.StatusCode,
                Message = badRequest.Message
            }.ToString());
        }
        else if (exception is BillingException billingException)
        {
            var (status, message) = Describe(billingException);
            if ((int)status >= 500)
            {
                _logger.LogError(billingException, "Billing request failed with status {StatusCode}", (int)status);
            }
            else
            {
                _logger.LogWarning("Billing request refused with status {StatusCode}: {Reason}", (int)status, billingException.Message);
            }

            if (billingException is BillingUnavailableException { RetryAfter: { } retryAfter })
            {
                context.Response.Headers.RetryAfter = ((int)Math.Ceiling(retryAfter.TotalSeconds)).ToString(CultureInfo.InvariantCulture);
            }

            context.Response.StatusCode = (int)status;
            await context.Response.WriteAsync(new ErrorDetails()
            {
                StatusCode = context.Response.StatusCode,
                Message = message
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

    // Shoppers get a message about what they can do; the billing system's own wording stays in the logs.
    private static (HttpStatusCode Status, string Message) Describe(BillingException exception) => exception switch
    {
        SubscriptionPlanNotFoundException => (HttpStatusCode.NotFound, exception.Message),
        PaymentMethodRequiredException => (HttpStatusCode.UnprocessableEntity, exception.Message),
        SubscriptionConflictException => (HttpStatusCode.Conflict, exception.Message),
        BillingRejectedException => (HttpStatusCode.UnprocessableEntity, "The billing system could not accept this request."),
        BillingConfigurationException => (HttpStatusCode.ServiceUnavailable, "Subscription billing is not available."),
        BillingUnavailableException => (HttpStatusCode.ServiceUnavailable, "The billing system is temporarily unavailable. Please try again shortly."),
        _ => (HttpStatusCode.BadGateway, "The billing system returned an unexpected response.")
    };
}
