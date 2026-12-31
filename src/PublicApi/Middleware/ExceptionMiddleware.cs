using System;
using System.Net;
using System.Threading.Tasks;
using BlazorShared.Models;
using Microsoft.AspNetCore.Http;
using Microsoft.eShopWeb.ApplicationCore.Exceptions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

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
        else if (DescribeKnownError(exception) is var (statusCode, message))
        {
            // Client errors are the caller's to fix; anything else needs an operator to see the cause.
            if (statusCode >= HttpStatusCode.InternalServerError)
            {
                _logger.LogError(exception, "Request failed with status {StatusCode}", (int)statusCode);
            }

            context.Response.StatusCode = (int)statusCode;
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

    private static (HttpStatusCode StatusCode, string Message)? DescribeKnownError(Exception exception) => exception switch
    {
        BadHttpRequestException ex => ((HttpStatusCode)ex.StatusCode, ex.Message),
        SubscriberNotFoundException ex => (HttpStatusCode.Unauthorized, ex.Message),
        SubscriptionPlanNotFoundException ex => (HttpStatusCode.NotFound, ex.Message),
        PaymentMethodRequiredException ex => (HttpStatusCode.UnprocessableEntity, ex.Message),
        BillingRejectedException ex => (HttpStatusCode.UnprocessableEntity, ex.Message),
        BillingUnavailableException { IsTransient: true } => (HttpStatusCode.ServiceUnavailable,
            "The billing system is temporarily unavailable. Please try again."),
        BillingUnavailableException => (HttpStatusCode.BadGateway, "The billing system could not process the request."),
        OptionsValidationException => (HttpStatusCode.ServiceUnavailable, "Billing is not configured on this server."),
        _ => null
    };
}
