using System;
using System.Net;
using System.Threading.Tasks;
using BlazorShared.Models;
using Microsoft.AspNetCore.Http;
using Microsoft.eShopWeb.ApplicationCore.Exceptions;
using Microsoft.eShopWeb.PublicApi.Maxio;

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

        if (exception is MaxioServiceException maxioException)
        {
            var status = MapMaxioStatus(maxioException);
            context.Response.StatusCode = (int)status;
            await context.Response.WriteAsync(new ErrorDetails
            {
                StatusCode = context.Response.StatusCode,
                Message = maxioException.Message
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

    private static HttpStatusCode MapMaxioStatus(MaxioServiceException exception)
    {
        if (exception.OutcomeUnknown)
        {
            return HttpStatusCode.ServiceUnavailable;
        }

        if (exception.CallerError)
        {
            return exception.StatusCode is >= HttpStatusCode.BadRequest and < HttpStatusCode.InternalServerError
                ? exception.StatusCode.Value
                : HttpStatusCode.BadRequest;
        }

        var status = exception.StatusCode;
        if (status is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden or HttpStatusCode.TooManyRequests)
        {
            // Our credential or quota, not the caller's fault.
            return HttpStatusCode.BadGateway;
        }

        if (status >= HttpStatusCode.BadRequest && status < HttpStatusCode.InternalServerError)
        {
            return status.Value; // validation/conflict is actionable by the caller
        }

        return HttpStatusCode.BadGateway;
    }
}
