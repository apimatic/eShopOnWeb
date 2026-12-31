using System;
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
        else if (exception is BillingException billingException)
        {
            context.Response.StatusCode = (int)StatusFor(billingException.Failure);
            _logger.Log(context.Response.StatusCode >= 500 ? LogLevel.Error : LogLevel.Warning,
                "Billing request {Method} {Path} failed with {Failure}. TraceId {TraceId}.",
                context.Request.Method, context.Request.Path, billingException.Failure, context.TraceIdentifier);

            // A billing message is written for the caller; provider details stay in the inner exception.
            await context.Response.WriteAsync(new ErrorDetails()
            {
                StatusCode = context.Response.StatusCode,
                Message = billingException.Message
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

    private static HttpStatusCode StatusFor(BillingFailure failure) => failure switch
    {
        BillingFailure.UnknownPlan => HttpStatusCode.NotFound,
        BillingFailure.Rejected => HttpStatusCode.UnprocessableEntity,
        BillingFailure.InProgress => HttpStatusCode.Conflict,
        BillingFailure.RateLimited => HttpStatusCode.ServiceUnavailable,
        BillingFailure.Timeout => HttpStatusCode.GatewayTimeout,
        _ => HttpStatusCode.BadGateway
    };
}
