using System;
using System.Net;
using System.Threading.Tasks;
using BlazorShared.Models;
using Microsoft.AspNetCore.Http;
using Microsoft.eShopWeb.ApplicationCore.Exceptions;
using Microsoft.eShopWeb.PublicApi.Subscriptions;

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

        if (exception is DuplicateException duplicationException)
        {
            await WriteError(context, HttpStatusCode.Conflict, duplicationException.Message);
        }
        else if (exception is MaxioApiException maxioException)
        {
            // Validation failures from Maxio are client errors; anything else
            // means the billing provider could not fulfil the request.
            var status = maxioException.StatusCode == HttpStatusCode.UnprocessableEntity
                ? HttpStatusCode.BadRequest
                : HttpStatusCode.BadGateway;
            await WriteError(context, status, $"Maxio request failed: {maxioException.Message}");
        }
        else if (exception is SubscriptionPlanNotFoundException)
        {
            await WriteError(context, HttpStatusCode.NotFound, exception.Message);
        }
        else if (exception is SubscriptionRequestException)
        {
            await WriteError(context, HttpStatusCode.BadRequest, exception.Message);
        }
        else if (exception is UnauthorizedAccessException)
        {
            await WriteError(context, HttpStatusCode.Unauthorized, exception.Message);
        }
        else
        {
            await WriteError(context, HttpStatusCode.InternalServerError, exception.Message);
        }
    }

    private static async Task WriteError(HttpContext context, HttpStatusCode status, string message)
    {
        context.Response.StatusCode = (int)status;
        await context.Response.WriteAsync(new ErrorDetails()
        {
            StatusCode = (int)status,
            Message = message
        }.ToString());
    }
}
