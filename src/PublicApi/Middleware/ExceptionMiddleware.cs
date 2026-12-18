using System;
using System.Net;
using System.Text.Json;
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
        else if (exception is MaxioBillingException billingException)
        {
            context.Response.StatusCode = billingException.StatusCode switch
            {
                (int)HttpStatusCode.BadRequest => StatusCodes.Status400BadRequest,
                (int)HttpStatusCode.Conflict => StatusCodes.Status409Conflict,
                (int)HttpStatusCode.UnprocessableEntity => StatusCodes.Status422UnprocessableEntity,
                (int)HttpStatusCode.TooManyRequests => StatusCodes.Status429TooManyRequests,
                _ => StatusCodes.Status502BadGateway
            };

            var payload = new
            {
                statusCode = context.Response.StatusCode,
                message = billingException.Message,
                errors = billingException.Errors
            };
            await context.Response.WriteAsync(JsonSerializer.Serialize(payload, new JsonSerializerOptions(JsonSerializerDefaults.Web)));
        }
        else if (exception is SubscriptionRequestException requestException)
        {
            context.Response.StatusCode = StatusCodes.Status400BadRequest;
            var payload = new
            {
                statusCode = context.Response.StatusCode,
                message = requestException.Message
            };
            await context.Response.WriteAsync(JsonSerializer.Serialize(payload, new JsonSerializerOptions(JsonSerializerDefaults.Web)));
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
