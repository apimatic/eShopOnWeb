using System;
using System.Net;
using System.Threading.Tasks;
using BlazorShared.Models;
using Microsoft.AspNetCore.Http;
using Microsoft.eShopWeb.ApplicationCore.Exceptions;
using Microsoft.eShopWeb.Infrastructure.Maxio;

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

        var (statusCode, message) = Classify(exception);
        context.Response.StatusCode = statusCode;
        await context.Response.WriteAsync(new ErrorDetails()
        {
            StatusCode = statusCode,
            Message = message
        }.ToString());
    }

    private static (int StatusCode, string Message) Classify(Exception exception)
    {
        return exception switch
        {
            DuplicateException duplicate => ((int)HttpStatusCode.Conflict, duplicate.Message),
            SubscriptionPlanNotFoundException plan => ((int)HttpStatusCode.BadRequest, plan.Message),
            MaxioConfigurationException configuration => ((int)HttpStatusCode.ServiceUnavailable, configuration.Message),
            MaxioApiException api => (
                api.StatusCode is HttpStatusCode.BadRequest or HttpStatusCode.UnprocessableEntity
                    ? (int)HttpStatusCode.BadRequest
                    : (int)HttpStatusCode.BadGateway,
                api.Message),
            UnauthorizedAccessException unauthorized => ((int)HttpStatusCode.Unauthorized, unauthorized.Message),
            _ => ((int)HttpStatusCode.InternalServerError, exception.Message)
        };
    }
}
