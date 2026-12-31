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

        var (statusCode, message) = exception switch
        {
            DuplicateException => (HttpStatusCode.Conflict, exception.Message),
            PlanNotFoundException => (HttpStatusCode.NotFound, exception.Message),
            BillingException billing => Describe(billing),
            // Malformed request bodies surface as exceptions in the Development environment.
            BadHttpRequestException badRequest => ((HttpStatusCode)badRequest.StatusCode, badRequest.Message),
            _ => (HttpStatusCode.InternalServerError, exception.Message)
        };

        context.Response.StatusCode = (int)statusCode;
        await context.Response.WriteAsync(new ErrorDetails()
        {
            StatusCode = context.Response.StatusCode,
            Message = message
        }.ToString());
    }

    private static (HttpStatusCode, string) Describe(BillingException exception)
    {
        var statusCode = exception.Failure switch
        {
            BillingFailure.Rejected => HttpStatusCode.UnprocessableEntity,
            BillingFailure.Misconfigured => HttpStatusCode.BadGateway,
            _ => HttpStatusCode.ServiceUnavailable
        };

        var message = exception.Errors.Count == 0
            ? exception.Message
            : $"{exception.Message} {string.Join(" ", exception.Errors)}";

        return (statusCode, message);
    }
}
