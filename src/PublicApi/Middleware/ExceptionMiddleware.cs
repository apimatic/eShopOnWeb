using System;
using System.Net;
using System.Threading.Tasks;
using BlazorShared.Models;
using Microsoft.AspNetCore.Http;
using Microsoft.eShopWeb.ApplicationCore.Exceptions;
using Microsoft.eShopWeb.Infrastructure.Services.Maxio;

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

        switch (exception)
        {
            case DuplicateException duplicationException:
                await WriteErrorAsync(context, HttpStatusCode.Conflict, duplicationException.Message);
                break;

            case UnauthorizedAccessException:
                await WriteErrorAsync(context, HttpStatusCode.Unauthorized, "Authentication is required.");
                break;

            case MaxioBillingException billingException:
                await WriteErrorAsync(context, (HttpStatusCode)billingException.StatusCode, billingException.Message);
                break;

            case MaxioApiException maxioException:
                await WriteMaxioErrorAsync(context, maxioException);
                break;

            default:
                await WriteErrorAsync(context, HttpStatusCode.InternalServerError, exception.Message);
                break;
        }
    }

    private static async Task WriteMaxioErrorAsync(HttpContext context, MaxioApiException exception)
    {
        // Bad credentials or a missing catalog are deployment problems, not caller errors.
        if (exception.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden
            || exception.StatusCode >= HttpStatusCode.InternalServerError)
        {
            await WriteErrorAsync(context, HttpStatusCode.BadGateway, "Maxio could not fulfill the request.");
            return;
        }

        var status = exception.StatusCode == HttpStatusCode.Conflict
            ? HttpStatusCode.Conflict
            : HttpStatusCode.BadRequest;
        var message = exception.Errors.Count > 0
            ? string.Join("; ", exception.Errors)
            : $"Maxio returned status {(int)exception.StatusCode}.";

        await WriteErrorAsync(context, status, message);
    }

    private static async Task WriteErrorAsync(HttpContext context, HttpStatusCode statusCode, string message)
    {
        context.Response.StatusCode = (int)statusCode;
        await context.Response.WriteAsync(new ErrorDetails()
        {
            StatusCode = context.Response.StatusCode,
            Message = message
        }.ToString());
    }
}
