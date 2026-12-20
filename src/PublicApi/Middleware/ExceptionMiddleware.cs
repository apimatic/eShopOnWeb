using System;
using System.Net;
using System.Threading.Tasks;
using BlazorShared.Models;
using Microsoft.AspNetCore.Http;
using Microsoft.eShopWeb.ApplicationCore.Exceptions;
using Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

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
            await WriteErrorAsync(context, HttpStatusCode.Conflict, duplicationException.Message);
        }
        else if (exception is MaxioDuplicateSubmissionException duplicateSubmissionException)
        {
            await WriteErrorAsync(context, HttpStatusCode.Conflict, duplicateSubmissionException.Message);
        }
        else if (exception is SubscriptionPlanNotFoundException planNotFoundException)
        {
            await WriteErrorAsync(context, HttpStatusCode.NotFound, planNotFoundException.Message);
        }
        else if (exception is PaymentMethodRequiredException paymentException)
        {
            await WriteErrorAsync(context, HttpStatusCode.BadRequest, paymentException.Message);
        }
        else if (exception is MaxioApiException maxioException)
        {
            // Upstream billing failures are not the caller's fault; do not expose raw bodies.
            await WriteErrorAsync(context, HttpStatusCode.BadGateway, maxioException.Message);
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
