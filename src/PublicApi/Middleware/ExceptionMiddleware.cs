using System;
using System.Net;
using System.Threading.Tasks;
using BlazorShared.Models;
using Microsoft.AspNetCore.Http;
using Microsoft.eShopWeb.ApplicationCore.Exceptions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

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

    private static HttpStatusCode StatusFor(BillingError error) => error switch
    {
        BillingError.UnknownPlan => HttpStatusCode.NotFound,
        BillingError.Rejected => HttpStatusCode.UnprocessableEntity,
        BillingError.InProgress => HttpStatusCode.Conflict,
        BillingError.Unavailable => HttpStatusCode.ServiceUnavailable,
        // Our credentials or the provider's answer: not something the caller can fix.
        _ => HttpStatusCode.BadGateway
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
        else if (exception is BillingException billingException)
        {
            // Billing messages are written for callers; provider details stay in the logs.
            context.Response.StatusCode = (int)StatusFor(billingException.Error);
            context.RequestServices.GetRequiredService<ILogger<ExceptionMiddleware>>().LogWarning(
                "Request {TraceIdentifier} failed in billing with {BillingError}: {StatusCode}.",
                context.TraceIdentifier, billingException.Error, context.Response.StatusCode);
            await context.Response.WriteAsync(new ErrorDetails()
            {
                StatusCode = context.Response.StatusCode,
                Message = billingException.Message
            }.ToString());
        }
        else if (exception is BadHttpRequestException badRequest)
        {
            // A body that is missing or is not valid JSON is the caller's mistake, not a server error.
            context.Response.StatusCode = badRequest.StatusCode;
            await context.Response.WriteAsync(new ErrorDetails()
            {
                StatusCode = context.Response.StatusCode,
                Message = "The request body is missing or is not valid JSON."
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
