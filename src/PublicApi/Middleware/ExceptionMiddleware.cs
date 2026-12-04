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

        if (exception is DuplicateException duplicationException)
        {
            await WriteAsync(context, HttpStatusCode.Conflict, duplicationException.Message);
        }
        else if (exception is NotFoundException notFound)
        {
            await WriteAsync(context, HttpStatusCode.NotFound, notFound.Message);
        }
        else if (exception is RequestValidationException invalid)
        {
            await WriteAsync(context, HttpStatusCode.BadRequest, invalid.Message);
        }
        else if (exception is ConflictException conflict)
        {
            await WriteAsync(context, HttpStatusCode.Conflict, conflict.Message);
        }
        else if (exception is UnprocessableException unprocessable)
        {
            await WriteAsync(context, HttpStatusCode.UnprocessableEntity, unprocessable.Message);
        }
        else if (exception is BillingUnavailableException unavailable)
        {
            await WriteAsync(context, HttpStatusCode.ServiceUnavailable, unavailable.Message);
        }        else
        {
            context.Response.StatusCode = (int)HttpStatusCode.InternalServerError;
            await context.Response.WriteAsync(new ErrorDetails()
            {
                StatusCode = context.Response.StatusCode,
                Message = exception.Message
            }.ToString());
        }
    }

    private static async Task WriteAsync(HttpContext context, HttpStatusCode status, string message)
    {
        context.Response.StatusCode = (int)status;
        await context.Response.WriteAsync(new ErrorDetails()
        {
            StatusCode = context.Response.StatusCode,
            Message = message
        }.ToString());
    }
}
