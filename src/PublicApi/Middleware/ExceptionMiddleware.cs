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

        int statusCode;
        if (exception is DuplicateException)
        {
            statusCode = (int)HttpStatusCode.Conflict;
        }
        else if (exception is SubscriptionPlanNotFoundException)
        {
            statusCode = (int)HttpStatusCode.NotFound;
        }
        else if (exception is SubscriptionConflictException)
        {
            statusCode = (int)HttpStatusCode.Conflict;
        }
        else if (exception is UnauthorizedAccessException)
        {
            statusCode = (int)HttpStatusCode.Unauthorized;
        }
        else if (exception is MaxioConfigurationException)
        {
            statusCode = (int)HttpStatusCode.ServiceUnavailable;
        }
        else if (exception is MaxioApiException maxioApiException)
        {
            statusCode = maxioApiException.StatusCode == 422
                ? (int)HttpStatusCode.UnprocessableEntity
                : (int)HttpStatusCode.BadGateway;
        }
        else
        {
            statusCode = (int)HttpStatusCode.InternalServerError;
        }

        context.Response.StatusCode = statusCode;
        await context.Response.WriteAsync(new ErrorDetails()
        {
            StatusCode = context.Response.StatusCode,
            Message = exception.Message
        }.ToString());
    }
}
