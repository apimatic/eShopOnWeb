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

    /// <summary>Maps billing-system failures to a caller-safe status and reason (never the SDK's own message).</summary>
    private static (int Status, string Message)? TranslateBilling(Exception ex) => ex switch
    {
        Billing.BillingException b => (b.StatusCode, b.Message),
        MaxioAdvancedBilling.Core.Exceptions.AuthSchemeException => (502, "The billing system is unavailable."),
        MaxioAdvancedBilling.Core.Exceptions.SdkTimeoutException => (504, "The billing system did not answer in time."),
        MaxioAdvancedBilling.Core.Exceptions.SdkConnectionException => (503, "The billing system is unreachable."),
        MaxioAdvancedBilling.Core.Exceptions.ResponseDeserializationException => (502, "The billing system returned a response that could not be processed."),
        MaxioAdvancedBilling.Core.Exceptions.ApiException a => ((int)a.StatusCode) switch
        {
            404 => (404, "Not found in the billing system."),
            401 or 403 => (502, "The billing system is unavailable."),
            429 => (503, "The billing system is busy; try again shortly."),
            >= 400 and < 500 => (422, "The billing system refused the request."),
            _ => (502, "The billing system failed.")
        },
        OperationCanceledException => (504, "The request was cancelled or took too long."),
        _ => null
    };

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
        else if (TranslateBilling(exception) is { } billing)
        {
            context.Response.StatusCode = billing.Status;
            await context.Response.WriteAsync(new ErrorDetails()
            {
                StatusCode = billing.Status,
                Message = billing.Message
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
