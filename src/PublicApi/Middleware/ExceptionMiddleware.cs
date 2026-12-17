using System;
using System.Net;
using System.Text.Json;
using System.Threading.Tasks;
using BlazorShared.Models;
using Microsoft.AspNetCore.Http;
using Microsoft.eShopWeb.ApplicationCore.Exceptions;

namespace Microsoft.eShopWeb.PublicApi.Middleware;

public class ExceptionMiddleware
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);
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
                context.Response.StatusCode = (int)HttpStatusCode.Conflict;
                await context.Response.WriteAsync(new ErrorDetails
                {
                    StatusCode = context.Response.StatusCode,
                    Message = duplicationException.Message
                }.ToString());
                break;
            case SubscriptionPlanNotFoundException notFoundException:
                context.Response.StatusCode = (int)HttpStatusCode.NotFound;
                await WriteErrorAsync(context, notFoundException.Message);
                break;
            case MaxioConfigurationException configurationException:
                context.Response.StatusCode = (int)HttpStatusCode.ServiceUnavailable;
                await WriteErrorAsync(context, configurationException.Message);
                break;
            case MaxioApiException maxioException:
                context.Response.StatusCode = MapMaxioStatusCode(maxioException.UpstreamStatusCode);
                await context.Response.WriteAsync(JsonSerializer.Serialize(new
                {
                    statusCode = context.Response.StatusCode,
                    message = maxioException.Message,
                    errors = maxioException.Errors
                }, JsonOptions));
                break;
            case ArgumentException argumentException:
                context.Response.StatusCode = (int)HttpStatusCode.BadRequest;
                await WriteErrorAsync(context, argumentException.Message);
                break;
            case UnauthorizedAccessException unauthorizedAccessException:
                context.Response.StatusCode = (int)HttpStatusCode.Unauthorized;
                await WriteErrorAsync(context, unauthorizedAccessException.Message);
                break;
            default:
                context.Response.StatusCode = (int)HttpStatusCode.InternalServerError;
                await context.Response.WriteAsync(new ErrorDetails
                {
                    StatusCode = context.Response.StatusCode,
                    Message = exception.Message
                }.ToString());
                break;
        }
    }

    private static async Task WriteErrorAsync(HttpContext context, string message)
    {
        await context.Response.WriteAsync(JsonSerializer.Serialize(new
        {
            statusCode = context.Response.StatusCode,
            message
        }, JsonOptions));
    }

    private static int MapMaxioStatusCode(int upstreamStatusCode)
    {
        return upstreamStatusCode switch
        {
            400 => (int)HttpStatusCode.BadRequest,
            404 => (int)HttpStatusCode.NotFound,
            409 => (int)HttpStatusCode.Conflict,
            422 => (int)HttpStatusCode.UnprocessableEntity,
            429 => (int)HttpStatusCode.TooManyRequests,
            _ => (int)HttpStatusCode.BadGateway
        };
    }
}
