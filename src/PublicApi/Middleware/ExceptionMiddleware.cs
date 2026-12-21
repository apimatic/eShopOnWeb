using System;
using System.Net;
using System.Threading.Tasks;
using BlazorShared.Models;
using Microsoft.AspNetCore.Http;
using Microsoft.eShopWeb.ApplicationCore.Exceptions;
using Microsoft.eShopWeb.PublicApi.Maxio;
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

        HttpStatusCode statusCode;
        string message;

        switch (exception)
        {
            case DuplicateException duplicate:
                statusCode = HttpStatusCode.Conflict;
                message = duplicate.Message;
                break;
            case PlanNotFoundException planNotFound:
                statusCode = HttpStatusCode.NotFound;
                message = planNotFound.Message;
                break;
            case SubscriptionUserNotFoundException userNotFound:
                statusCode = HttpStatusCode.NotFound;
                message = userNotFound.Message;
                break;
            case MaxioApiException maxioError:
                statusCode = MapMaxioStatus(maxioError.StatusCode);
                message = maxioError.Message;
                break;
            default:
                statusCode = HttpStatusCode.InternalServerError;
                message = exception.Message;
                break;
        }

        context.Response.StatusCode = (int)statusCode;
        await context.Response.WriteAsync(new ErrorDetails()
        {
            StatusCode = context.Response.StatusCode,
            Message = message
        }.ToString());
    }

    private static HttpStatusCode MapMaxioStatus(HttpStatusCode upstream) => upstream switch
    {
        HttpStatusCode.BadRequest => HttpStatusCode.BadRequest,
        HttpStatusCode.NotFound => HttpStatusCode.NotFound,
        HttpStatusCode.Conflict => HttpStatusCode.Conflict,
        HttpStatusCode.UnprocessableEntity => HttpStatusCode.UnprocessableEntity,
        _ => HttpStatusCode.BadGateway
    };
}
