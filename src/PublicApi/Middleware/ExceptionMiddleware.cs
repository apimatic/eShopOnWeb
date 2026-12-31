using System;
using System.Net;
using System.Threading.Tasks;
using BlazorShared.Models;
using Microsoft.AspNetCore.Http;
using Microsoft.eShopWeb.ApplicationCore.Exceptions;
using Microsoft.Extensions.Options;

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

        var (statusCode, message) = exception switch
        {
            DuplicateException => (HttpStatusCode.Conflict, exception.Message),
            SubscriptionPlanNotFoundException => (HttpStatusCode.NotFound, exception.Message),
            ShopperNotFoundException => (HttpStatusCode.Unauthorized, exception.Message),
            BillingRejectedException => (HttpStatusCode.UnprocessableEntity, exception.Message),
            // The details are about our integration or its configuration, so they are only logged.
            BillingUnavailableException or OptionsValidationException =>
                (HttpStatusCode.ServiceUnavailable, "Subscription billing is temporarily unavailable. Please try again later."),
            // E.g. a malformed JSON body.
            BadHttpRequestException badRequest => ((HttpStatusCode)badRequest.StatusCode, exception.Message),
            _ => (HttpStatusCode.InternalServerError, exception.Message)
        };

        context.Response.StatusCode = (int)statusCode;
        await context.Response.WriteAsync(new ErrorDetails()
        {
            StatusCode = context.Response.StatusCode,
            Message = message
        }.ToString());
    }
}
