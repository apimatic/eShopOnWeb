using System;
using System.Net;
using System.Threading.Tasks;
using BlazorShared.Models;
using Microsoft.AspNetCore.Http;
using Microsoft.eShopWeb.ApplicationCore.Billing;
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

    private static (int StatusCode, string Message) MapBillingFailure(BillingProviderException exception)
    {
        if (exception is BillingTimeoutException)
        {
            return ((int)HttpStatusCode.GatewayTimeout, "The billing provider did not respond in time.");
        }

        return exception.FailureKind switch
        {
            BillingFailureKind.Validation => ((int)HttpStatusCode.UnprocessableEntity, exception.Message),
            BillingFailureKind.Unavailable => ((int)HttpStatusCode.ServiceUnavailable, "The billing provider is temporarily unavailable."),
            BillingFailureKind.Transport => ((int)HttpStatusCode.ServiceUnavailable, "The billing provider could not be reached."),
            BillingFailureKind.Timeout => ((int)HttpStatusCode.GatewayTimeout, "The billing provider did not respond in time."),
            BillingFailureKind.ResponseUnreadable => ((int)HttpStatusCode.BadGateway, "The billing provider returned a response that could not be processed."),
            BillingFailureKind.UnknownOutcome => ((int)HttpStatusCode.ServiceUnavailable, "The billing outcome could not be confirmed. Retry shortly."),
            _ => ((int)HttpStatusCode.BadGateway, "The billing provider is unavailable.")
        };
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
        else if (exception is InvalidSubscriptionPlanException invalidPlanException)
        {
            context.Response.StatusCode = (int)HttpStatusCode.BadRequest;
            await context.Response.WriteAsync(new ErrorDetails()
            {
                StatusCode = context.Response.StatusCode,
                Message = invalidPlanException.Message
            }.ToString());
        }
        else if (exception is SubscriptionPlanCatalogUnavailableException)
        {
            context.Response.StatusCode = (int)HttpStatusCode.ServiceUnavailable;
            await context.Response.WriteAsync(new ErrorDetails()
            {
                StatusCode = context.Response.StatusCode,
                Message = "The subscription plan catalog is temporarily unavailable."
            }.ToString());
        }
        else if (exception is SubscriptionClaimInProgressException)
        {
            context.Response.StatusCode = (int)HttpStatusCode.Conflict;
            await context.Response.WriteAsync(new ErrorDetails()
            {
                StatusCode = context.Response.StatusCode,
                Message = "A subscription request is already in progress. Retry shortly."
            }.ToString());
        }
        else if (exception is BillingProviderException billingException)
        {
            var (statusCode, message) = MapBillingFailure(billingException);
            context.Response.StatusCode = statusCode;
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
}
