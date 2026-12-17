using System;
using System.Net;
using System.Text.Json;
using System.Threading.Tasks;
using BlazorShared.Models;
using Microsoft.AspNetCore.Http;
using Microsoft.eShopWeb.ApplicationCore.Exceptions;
using Microsoft.eShopWeb.ApplicationCore.Payments;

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
            return;
        }

        if (exception is ApiException apiException)
        {
            context.Response.StatusCode = apiException.StatusCode;
            await WriteErrorAsync(context, apiException.Message, apiException.Code, apiException.DebugId);
            return;
        }

        if (exception is PayPalApiException payPalException)
        {
            context.Response.StatusCode = payPalException.StatusCode is >= 400 and < 500 ? (int)HttpStatusCode.UnprocessableEntity : (int)HttpStatusCode.BadGateway;
            await WriteErrorAsync(context, payPalException.Message, payPalException.ErrorName, payPalException.DebugId);
            return;
        }

        context.Response.StatusCode = (int)HttpStatusCode.InternalServerError;
        await context.Response.WriteAsync(new ErrorDetails()
        {
            StatusCode = context.Response.StatusCode,
            Message = exception.Message
        }.ToString());
    }

    private static async Task WriteErrorAsync(HttpContext context, string message, string? code, string? debugId)
    {
        var payload = new System.Collections.Generic.Dictionary<string, object?>
        {
            ["statusCode"] = context.Response.StatusCode,
            ["StatusCode"] = context.Response.StatusCode,
            ["message"] = message,
            ["Message"] = message,
            ["code"] = code,
            ["Code"] = code,
            ["debugId"] = debugId,
            ["DebugId"] = debugId
        };
        await context.Response.WriteAsync(JsonSerializer.Serialize(payload));
    }
}
